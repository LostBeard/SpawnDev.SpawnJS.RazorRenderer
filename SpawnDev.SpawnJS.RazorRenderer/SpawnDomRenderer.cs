using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SpawnDev.SpawnJS.JSObjects;
using System.ComponentModel;
using IComponent = Microsoft.AspNetCore.Components.IComponent;

namespace SpawnDev.SpawnJS.RazorRenderer;

/// <summary>
/// An <em>interactive</em> Blazor renderer that runs entirely in .NET WASM (no Blazor JS runtime, no
/// circuit) and applies each <see cref="RenderBatch"/> straight to the real DOM through SpawnJS.
/// <para>
/// This is a faithful C# port of Blazor's <c>BrowserRenderer</c>/<c>LogicalElements</c> (the code that
/// normally lives in <c>Web.JS</c> and consumes the render batch on the JS side). Here the batch never
/// leaves .NET: the same edit stream is walked in C# and every mutation is a typed SpawnJS DOM call.
/// Real <c>@onclick</c>, <c>@bind</c>, <c>StateHasChanged</c>, component lifecycle and event
/// callbacks all work - the component model is genuine Blazor, only the renderer is ours.
/// </para>
/// <para>
/// Registered as a DI singleton by <c>AddRazorRenderer()</c>; one renderer hosts many root components. As an
/// <see cref="IAsyncBackgroundService"/>, when it starts in a <see cref="GlobalScope.Window"/> scope it renders
/// every registered <see cref="SpawnJSRootComponentMapping"/> (from <c>SpawnJSAppBuilder.RootComponents</c>) into
/// its target - an existing element, a selector, a new element, or a shadow root - so a component tree mounts at
/// startup much like Blazor's <c>WebAssemblyHostBuilder.RootComponents</c>.
/// </para>
/// <para>
/// It also owns the app's <see cref="SharedStyleSheet"/>s: sheets registered here (or via
/// <c>RootComponents.AddSharedStyleSheet</c>) are attached as <c>&lt;link&gt;</c> elements into the document (for
/// light-DOM roots) and into each shadow root (which do not inherit document styles), and are repointed or removed
/// live as the sheet changes.
/// </para>
/// </summary>
public sealed class SpawnDomRenderer : Renderer, IBackgroundService
{
    /// <summary>
    /// Resolves once SpawnDomRenderer.InitAsync has finished loading<br/>
    /// WARNING: Do NOT await this inside IAsyncBackgroundService.Ready Task in another service as <br/>
    /// SpawnDomRenderer does not init until AFTER all IAsyncBackgroundService.Ready Tasks have completed.<br/>
    /// </summary>
    public Task Ready
    {
        get
        {
            // if _backgroundServiceManager is null and !_initStarted start InitAsync
            if (_backgroundServiceManager is null && !_initStarted) _ = InitAsync();
            return _init.Task;
        }
    }

    TaskCompletionSource _init = new TaskCompletionSource();

    /// <summary>
    /// Raised after each render batch has been applied to the DOM. <c>firstRender</c> is true only for
    /// the first batch. Mirrors <see cref="Microsoft.AspNetCore.Components.ComponentBase"/>'s
    /// OnAfterRender, but at the renderer level so a background <b>service</b> (which is not a component)
    /// can react to rendering - e.g. run one-time work once the UI exists. Handlers run on the renderer
    /// Dispatcher, so they may safely touch component state. Exceptions are routed to the renderer's
    /// error handler and never break the render.
    /// </summary>
    public event Action<bool>? OnAfterRender;
    /// <summary>
    /// Async counterpart of <see cref="OnAfterRender"/>. Raised after each render batch is applied.
    /// Handlers are invoked on the Dispatcher but are NOT awaited by the render pipeline (fire-and-forget
    /// with fault observation), so a long-running handler will not block rendering. <c>firstRender</c> is
    /// true only for the first batch.
    /// </summary>
    public event Func<bool, Task>? OnAfterRenderAsync;
    bool _hasRendered;

    const string SvgNamespace = "http://www.w3.org/2000/svg";
    const string MathMLNamespace = "http://www.w3.org/1998/Math/MathML";

    readonly SpawnJSRuntime _js;
    readonly Document _document;
    // Blazor WebAssembly's choice: one thread (the browser runtime has no SynchronizationContext unless it is the
    // multithreaded build) = an inline dispatcher whose CheckAccess is always true, so StateHasChanged() from a native JS
    // callback works; anything else (desktop, threaded WASM) keeps the default synchronization-context dispatcher.
    readonly Dispatcher _dispatcher = OperatingSystem.IsBrowser() && SynchronizationContext.Current is null
        ? new SingleThreadDispatcher()
        : Dispatcher.CreateDefault();

    /// <summary>Maps a Blazor component id to the logical element it renders into.</summary>
    readonly Dictionary<int, LogicalElement> _componentLocations = new();

    /// <summary>Root logical elements whose (host) contents must be cleared on their first render.</summary>
    readonly HashSet<LogicalElement> _clearOnFirstRender = new();

    Uri _appBaseUri;

    /// <summary>
    /// Maps a captured <c>@ref</c> id (the immutable <see cref="ElementReference.Id"/> the framework
    /// generates once per element insert) to the logical element that owns it. This is how a component
    /// resolves an <see cref="ElementReference"/> back to its live SpawnJS node <em>without</em> a document
    /// query - so it works identically inside a shadow root, where <c>getElementById</c>/<c>querySelector</c>
    /// cannot reach.
    /// </summary>
    readonly Dictionary<string, LogicalElement> _refCaptures = new();

    // ── Trusted Types ──
    // DOMParser.parseFromString is a Trusted Types injection sink. On a host page whose CSP enforces
    // `require-trusted-types-for 'script'` (e.g. YouTube, Gmail) it throws
    // "This document requires 'TrustedHTML'" for a plain string, which used to abort a render batch
    // mid-mutation (swallowed by HandleException) and leave the shadow DOM half-updated. On such pages we
    // route markup through a policy; on every other page (no Trusted Types) we pass the raw string as before.
    TrustedTypePolicy? _markupPolicy;
    bool _markupPolicyResolved;
    Callback? _markupCreateHtml;

    SpawnJSRootComponentMappingCollection _rootComponentMappings;
    /// <summary>
    /// Root component mappings
    /// </summary>
    public IEnumerable<SpawnJSRootComponentMapping> RootComponentMappings => _rootComponentMappings;

    IBackgroundServiceManager? _backgroundServiceManager;

    /// <summary>Constructs the renderer. Called by DI; components resolve services from <paramref name="serviceProvider"/>.</summary>
    public SpawnDomRenderer(IServiceProvider serviceProvider, SpawnJSRuntime js, SpawnJSRootComponentMappingCollection rootComponentMappings)
        : this(serviceProvider, js, rootComponentMappings, null!, NullLoggerFactory.Instance) { }

    /// <summary>Constructs the renderer. Called by DI; components resolve services from <paramref name="serviceProvider"/>.</summary>
    public SpawnDomRenderer(IServiceProvider serviceProvider, SpawnJSRuntime js, SpawnJSRootComponentMappingCollection rootComponentMappings, IBackgroundServiceManager backgroundServiceManager)
        : this(serviceProvider, js, rootComponentMappings, backgroundServiceManager, NullLoggerFactory.Instance) { }

    /// <summary>Constructs the renderer with an explicit logger factory.</summary>
    public SpawnDomRenderer(IServiceProvider serviceProvider, SpawnJSRuntime js, SpawnJSRootComponentMappingCollection rootComponentMappings, IBackgroundServiceManager backgroundServiceManager, ILoggerFactory loggerFactory)
        : base(serviceProvider, loggerFactory)
    {
        _js = js;
        // 🔴 TAG EVERY @ref THIS RENDERER CAPTURES. The framework stamps whatever this property holds onto
        // each ElementReference as it is captured, and Blazor's own `As<T>()` resolves a reference by
        // asking what its Context is. With nothing here the answer was null, that extension returned a
        // null-forgiving null, and callers got a bare NullReferenceException naming nothing.
        //
        // ⚠️ SET IN THE CONSTRUCTOR, and it has to be: the base property is not virtual, and a reference
        // already tagged with null cannot be retro-fitted. See ElementReferenceExtensions beside this file.
        ElementReferenceContext = new SpawnDomElementReferenceContext(this);
        _document = _js.Get<Document>("document")!;
        _rootComponentMappings = rootComponentMappings;
        _appBaseUri = new Uri(_js.AppBaseUri);
        if (_js.GlobalScope == GlobalScope.Window)
        {
            foreach (var styleSheetUrl in _rootComponentMappings.StyleSheets)
            {
                TryAddSharedStyleSheet(styleSheetUrl, out _);
            }
        }
        _backgroundServiceManager = backgroundServiceManager;
        // SpawnDomRenderer uses post IAsyncBackgroundService startup which means all IBackgroundService and IAsyncBackgroundService services have started completely.
        // This way startup mirrors how it works with SpawnDev.BlazorJS where no razor pages are rendered until AFTER all IAsyncBackgroundService services have started completely.
        // if _backgroundServiceManager is null, the first get of Ready will start InitAsync
        _backgroundServiceManager?.OnStarted += (bgServiceManager, globalScope) => InitAsync();
    }
    bool _initStarted = false;
    /// <summary>
    /// The service BackgroundServiceManager will autostart this service be cause it implements IAsyncBackgroundService<br/>
    /// Used to render registered Window components on start up when in a Window global scope
    /// </summary>
    /// <returns></returns>
    private async Task InitAsync()
    {
        if (_initStarted) return;
        _initStarted = true;
        try
        {
            // Question: Do we need to wait for DOMContentLoaded event / readyState != "loading"?
            // Render any _rootComponentMappings IF JS.GlobalScope == Window
            if (_js.GlobalScope == GlobalScope.Window)
            {
                if (_document != null && _rootComponentMappings.Any())
                {
                    UpdateDocumentCSS(true);
                    foreach (var component in _rootComponentMappings)
                    {
                        await RenderMapping(component);
                    }
                }
            }
            _init.TrySetResult();
        }
        catch (Exception ex)
        {
            _init.TrySetException(ex);
        }
    }
    /// <summary>
    /// This method adds are remove the 
    /// </summary>
    void UpdateDocumentCSS(bool skipRemoveCheck = false)
    {
        var anyNonShadow = _rootComponentMappings.Any(o => o.ShadowRootOptions == null);
        if (anyNonShadow)
        {
            // becuase there are non-shadow root mappings we add the style sheets to the document
            // add the style sheets to the shadow root (they don't inherit from document)
            foreach (var styleSheetUrl in SharedStyleSheets)
            {
                using var linkElement = GetStyleSheet(_document, styleSheetUrl.Href);
                if (linkElement != null) continue;
                using var linkElementNew = AttachStyleSheet(_document, styleSheetUrl.Href);
            }
        }
        else if (!skipRemoveCheck)
        {
            // none. remove the css
            foreach (var styleSheetUrl in SharedStyleSheets)
            {
                using var linkElement = GetStyleSheet(_document, styleSheetUrl.Href);
                linkElement?.Remove();
            }
        }
    }
    /// <summary>
    /// Shared style sheets
    /// </summary>
    public IEnumerable<SharedStyleSheet> SharedStyleSheets => _SharedStyleSheets;
    List<SharedStyleSheet> _SharedStyleSheets = new List<SharedStyleSheet>();
    /// <summary>
    /// Add a SharedStyleSheet
    /// </summary>
    /// <param name="styleSheetUrl"></param>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    public SharedStyleSheet AddSharedStyleSheet(string styleSheetUrl)
    {
        var url = new Uri(_appBaseUri, styleSheetUrl).ToString();
        if (_SharedStyleSheets.Any(o => o.Href == url)) throw new Exception("Already exists");
        var sharedStyleSheet = new SharedStyleSheet(url);
        sharedStyleSheet.OnStyleSheetsChanged += CssStyleSheet_OnStyleSheetsChanged;
        sharedStyleSheet.OnStyleSheetRemoved += CssStyleSheet_OnStyleSheetsChanged;
        _SharedStyleSheets.Add(sharedStyleSheet);
        return sharedStyleSheet;
    }
    /// <summary>
    /// Tries adding a new SharedStyleSheet usign the specified styleSheetUrl and returne ture if a new one was added<br/>
    /// sharedStyleSheet will be set to an the existing SharedStyleSheet if one exists or the new one if one was created
    /// </summary>
    /// <param name="styleSheetUrl"></param>
    /// <param name="sharedStyleSheet"></param>
    /// <returns></returns>
    public bool TryAddSharedStyleSheet(string styleSheetUrl, out SharedStyleSheet sharedStyleSheet)
    {
        var url = new Uri(_appBaseUri, styleSheetUrl).ToString();
        sharedStyleSheet = _SharedStyleSheets.FirstOrDefault(o => o.Href == url)!;
        if (sharedStyleSheet != null) return false;
        sharedStyleSheet = new SharedStyleSheet(url);
        sharedStyleSheet.OnStyleSheetsChanged += CssStyleSheet_OnStyleSheetsChanged;
        sharedStyleSheet.OnStyleSheetRemoved += CssStyleSheet_OnStyleSheetsChanged;
        _SharedStyleSheets.Add(sharedStyleSheet);
        return true;
    }
    /// <summary>
    /// Returns the SharedStyleSheet associeted wit hthe specified styleSheetUrl or null
    /// </summary>
    /// <param name="styleSheetUrl"></param>
    /// <returns></returns>
    public SharedStyleSheet? GetSharedStyleSheet(string styleSheetUrl)
    {
        var url = new Uri(_appBaseUri, styleSheetUrl).ToString();
        return _SharedStyleSheets.FirstOrDefault(o => o.Href == url);
    }
    /// <summary>
    /// Remove a SharedStyleSheet
    /// </summary>
    /// <param name="sharedStyleSheetUrl"></param>
    /// <returns></returns>
    public bool RemoveSharedStyleSheet(string sharedStyleSheetUrl)
    {
        var sharedStyleSheet = GetSharedStyleSheet(sharedStyleSheetUrl);
        if (sharedStyleSheet == null) return false;
        return RemoveSharedStyleSheet(sharedStyleSheet);
    }
    /// <summary>
    /// Remove a SharedStyleSheet
    /// </summary>
    /// <param name="sharedStyleSheet"></param>
    /// <returns></returns>
    public bool RemoveSharedStyleSheet(SharedStyleSheet sharedStyleSheet)
    {
        if (sharedStyleSheet == null || !_SharedStyleSheets.Contains(sharedStyleSheet)) return false;
        sharedStyleSheet.OnStyleSheetsChanged -= CssStyleSheet_OnStyleSheetsChanged;
        sharedStyleSheet.OnStyleSheetRemoved -= CssStyleSheet_OnStyleSheetsChanged;
        _SharedStyleSheets.Remove(sharedStyleSheet);
        sharedStyleSheet.Remove();  // this will make sure Removed is true on the SharedStyleSheet
        // remove from document
        var nonShadowRoot = _rootComponentMappings.Any(o => o.ShadowRoot == null);
        if (nonShadowRoot)
        {
            using var linkElement = GetStyleSheet(_document, sharedStyleSheet.Href);
            linkElement?.Remove();
        }
        // remove from shadow dom root nodes
        foreach (var component in _rootComponentMappings)
        {
            if (component.ShadowRoot != null)
            {
                using var linkElement = GetStyleSheet(component.ShadowRoot, sharedStyleSheet.Href);
                linkElement?.Remove();
            }
        }
        return true;
    }
    void CssStyleSheet_OnStyleSheetsChanged(SharedStyleSheet sharedStyleSheet)
    {
        RemoveSharedStyleSheet(sharedStyleSheet);
    }
    private void CssStyleSheet_OnStyleSheetsChanged(SharedStyleSheet sharedStyleSheet, string oldHref)
    {
        // remove from document
        var nonShadowRoot = _rootComponentMappings.Any(o => o.ShadowRoot == null);
        if (nonShadowRoot)
        {
            using var linkElement = GetStyleSheet(_document, oldHref);
            linkElement?.SetAttribute("href", sharedStyleSheet.Href);
        }
        // remove from shadow dom root nodes
        foreach (var component in _rootComponentMappings)
        {
            if (component.ShadowRoot != null)
            {
                using var linkElement = GetStyleSheet(component.ShadowRoot, oldHref);
                linkElement?.SetAttribute("href", sharedStyleSheet.Href);
            }
        }
    }

    async Task RenderMapping(SpawnJSRootComponentMapping component)
    {
        if (_js.GlobalScope != GlobalScope.Window) return;
        // render
        if (component.Host == null)
        {
            if (!string.IsNullOrEmpty(component.Selector))
            {
                component.Host = _document.QuerySelector(component.Selector);
                if (component.Host == null)
                {
                    // should we throw, log it, ignore it (host not found)?
                    return;
                }
            }
            else
            {
                // when neither a Host or a Selector ar specified it means we simply create a new host
                component.Host = _document.CreateElement("div");
                using var body = _document.Body;
                body!.Append(component.Host);
            }
        }
        // Apply the component.HostStyle (if one was set)
        if (!string.IsNullOrEmpty(component.HostStyle))
        {
            component.Host.SetAttribute("style", component.HostStyle);
        }
        // if component.ShadowRootOptions is set, we are rendering to the host shadow root instead of the host itself
        if (component.ShadowRootOptions != null)
        {
            component.ShadowRoot = component.Host.AttachShadow(component.ShadowRootOptions);
            // add the style sheets to the shadow root (they don't inherit from document)
            foreach (var styleSheetUrl in SharedStyleSheets)
            {
                using var linkElement = AttachStyleSheet(component.ShadowRoot, styleSheetUrl.Href);
            }
            // fire the host config callback now that the host is known (style sheets already applied)
            if (component.ConfigureHostCallback != null)
            {
                await component.ConfigureHostCallback(component);
            }
            // render the component
            component.ComponentId = await RenderComponentAsync(component.ComponentType, component.ShadowRoot, component.Parameters);
        }
        else
        {
            // fire the host config callback now that the host is known (style sheets already applied)
            if (component.ConfigureHostCallback != null)
            {
                await component.ConfigureHostCallback(component);
            }
            // render the component
            component.ComponentId = await RenderComponentAsync(component.ComponentType, component.Host, component.Parameters);
        }
    }

    /// <inheritdoc/>
    public override Dispatcher Dispatcher => _dispatcher;

    /// <inheritdoc/>
    protected override void HandleException(Exception exception)
        => _js.LogError($"[SpawnDomRenderer] Unhandled render exception: {exception}");

    // ───────────────────────────────────────────────────────── mounting ──

    /// <summary>
    /// Renders <typeparamref name="TComponent"/> as a root component into <paramref name="host"/> (an
    /// element or shadow root). The host's existing children are cleared. Returns the component id.
    /// </summary>
    public Task<int> RenderComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(Node host, Dictionary<string, object?>? parameters = null)
        where TComponent : IComponent
        => RenderComponentAsync(typeof(TComponent), host, parameters);

    /// <summary>
    /// Renders <typeparamref name="TComponent"/> as a root component into <paramref name="host"/> with the
    /// given root parameters.
    /// </summary>
    public Task<int> RenderComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(Node host, ParameterView parameters)
        where TComponent : IComponent
        => RenderComponentAsync(typeof(TComponent), host, parameters);

    /// <summary>
    /// Renders <paramref name="componentType"/> as a root component into <paramref name="host"/>.
    /// </summary>
    public Task<int> RenderComponentAsync([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, Node host, Dictionary<string, object?>? parameters = null)
        => RenderComponentAsync(componentType, host, parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters));

    /// <summary>
    /// Renders <paramref name="componentType"/> as a root component into <paramref name="host"/> with the
    /// given root parameters.
    /// </summary>
    public Task<int> RenderComponentAsync([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, Node host, ParameterView parameters)
    {
        return Dispatcher.InvokeAsync(async () =>
        {
            // The renderer takes its OWN reference to the host: it used to keep the caller's wrapper, so a caller that
            // disposed it after mounting (`using var host = ...`) left the renderer a dead reference, and the next update
            // that moved or removed nodes threw a NullReferenceException in GetRootNode (measured 2026-12-11). Same
            // runtime type as the caller's, because the logical tree tests it (Element / DocumentFragment).
            var rootLogical = new LogicalElement { Node = OwnReference(host) };
            var component = InstantiateComponent(componentType);
            var componentId = AssignRootComponentId(component);
            _componentLocations[componentId] = rootLogical;
            _clearOnFirstRender.Add(rootLogical);
            await RenderRootComponentAsync(componentId, parameters);
            return componentId;
        });
    }

    static Node OwnReference(Node host) => host switch
    {
        ShadowRoot => host.JSRefAs<ShadowRoot>(),
        DocumentFragment => host.JSRefAs<DocumentFragment>(),
        Element => host.JSRefAs<Element>(),
        _ => host.JSRefAs<Node>(),
    };

    // ─────────────────────────────────────────────── element references ──

    /// <summary>
    /// Tags every <c>@ref</c> this renderer captures with a context naming this renderer, so an
    /// <see cref="ElementReference"/> can be resolved later without knowing where it came from.
    /// </summary>
    /// <remarks>
    /// 🔴 THIS IS WHAT MAKES <c>ElementReference.As&lt;T&gt;()</c> WORK HERE. The framework stamps whatever
    /// this property returns onto each captured reference, and Blazor's own extension resolves a reference
    /// by asking whether its context is a <c>WebElementReferenceContext</c>. Without a context of our own
    /// the answer was "no" and that extension returned <see langword="null"/> - a null-forgiving null from a
    /// method whose signature promises a value, so callers got a bare <c>NullReferenceException</c> naming
    /// nothing. See the <c>As&lt;T&gt;()</c> in <c>ElementReferenceExtensions</c> beside this file.
    /// </remarks>
    /// <summary>
    /// Resolves an <see cref="ElementReference"/> captured with <c>@ref</c> to the live SpawnJS node the
    /// renderer created for it, reinterpreted as <typeparamref name="T"/> (e.g. <c>HTMLVideoElement</c>).
    /// Returns <see langword="null"/> if the reference is default or its element has left the tree.
    /// <para>
    /// Unlike a <c>document.getElementById</c>/<c>querySelector</c> lookup, this reaches the element through
    /// the renderer's own logical tree, so it works identically whether the component is mounted in the light
    /// DOM or inside a shadow root. The returned wrapper is a fresh JS reference the caller owns and disposes.
    /// </para>
    /// </summary>
    public T? GetElement<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(ElementReference reference) where T : SpawnJSObject
        => string.IsNullOrEmpty(reference.Id) ? null
         : _refCaptures.TryGetValue(reference.Id, out var le) ? le.Node.JSRefAs<T>()
         : null;

    /// <summary>
    /// Resolves an <see cref="ElementReference"/> to the underlying <see cref="Node"/> the renderer holds for
    /// it (shadow-root safe, no document query). Returns <see langword="null"/> if unresolved. Prefer
    /// <see cref="GetElement{T}"/> when a typed wrapper is wanted.
    /// </summary>
    public Node? GetElementNode(ElementReference reference)
        => string.IsNullOrEmpty(reference.Id) ? null
         : _refCaptures.TryGetValue(reference.Id, out var le) ? le.Node
         : null;

    // ───────────────────────────────────────────────────── stylesheets ──

    // adoptedStyleSheets is a read-only property whose value is a mutable ObservableArray - you PUSH a sheet
    // into it, you do not reassign it (that is why the SpawnJS wrappers expose it get-only). ShadowRoot and
    // Document each carry it (the DocumentOrShadowRoot mixin), so these are typed overloads rather than one
    // Node method - no reaching around the wrappers.

    /// <summary>
    /// Creates a constructable stylesheet from <paramref name="css"/> and adopts it into a shadow root, so
    /// its rules apply INSIDE that root - the only way to style a component mounted in a shadow root, since a
    /// host-page <c>&lt;link&gt;</c>/<c>&lt;style&gt;</c> cannot cross the boundary.
    /// <para>The returned sheet is shareable: adopt the SAME sheet into many roots and a later
    /// <see cref="CSSStyleSheet.ReplaceSync"/> updates every one at once (live theme switching). Caller owns it.</para>
    /// </summary>
    public CSSStyleSheet AdoptStyleSheet(ShadowRoot root, string css)
    {
        var sheet = MakeStyleSheet(css);
        AdoptStyleSheet(root, sheet);
        return sheet;
    }

    /// <summary>Adopts an existing (possibly shared) <paramref name="sheet"/> into a shadow root.</summary>
    public void AdoptStyleSheet(ShadowRoot root, CSSStyleSheet sheet)
    {
        using var adopted = root.AdoptedStyleSheets;
        adopted.Push(sheet);
    }

    /// <summary>
    /// Creates a constructable stylesheet from <paramref name="css"/> and adopts it into a document (the
    /// light-DOM equivalent - applies to everything the document renders). Returns the shareable sheet.
    /// </summary>
    public CSSStyleSheet AdoptStyleSheet(Document root, string css)
    {
        var sheet = MakeStyleSheet(css);
        AdoptStyleSheet(root, sheet);
        return sheet;
    }

    /// <summary>Adopts an existing (possibly shared) <paramref name="sheet"/> into a document.</summary>
    public void AdoptStyleSheet(Document root, CSSStyleSheet sheet)
    {
        using var adopted = root.AdoptedStyleSheets;
        adopted.Push(sheet);
    }

    static CSSStyleSheet MakeStyleSheet(string css)
    {
        var sheet = new CSSStyleSheet();
        sheet.ReplaceSync(css);
        return sheet;
    }

    // Link-based alternative to AdoptStyleSheet: loads a stylesheet BY URL through code (no page edit needed).
    // A <link> appended INTO a shadow root loads and scopes to that root; appended to the document head it
    // covers the light DOM. This is how an app self-loads all its CSS - its own, a theme file, or the
    // build's auto-generated {App}.styles.css scoped bundle - with only the app script on the page.

    /// <summary>
    /// Returns the link element with the specified href using querySelector if it exists
    /// </summary>
    public Element? GetStyleSheet(Document document, string href)
    {
        if (document == null) return null;
        var linkElement = document.QuerySelector($"link[rel=\"stylesheet\"][href=\"{href}\"]");
        return linkElement;
    }

    /// <summary>
    /// Returns the link element with the specified href using querySelector if it exists
    /// </summary>
    public Element? GetStyleSheet(ShadowRoot root, string href)
    {
        if (root == null) return null;
        var linkElement = root.QuerySelector($"link[rel=\"stylesheet\"][href=\"{href}\"]");
        return linkElement;
    }

    /// <summary>
    /// Creates a <c>&lt;link rel="stylesheet"&gt;</c> for <paramref name="href"/> and appends it INTO
    /// <paramref name="root"/>, so the sheet loads and applies inside that shadow root. Returns the link
    /// element - change its <c>href</c> later (e.g. to swap a theme) or remove it to unload the sheet.
    /// </summary>
    public Element AttachStyleSheet(ShadowRoot root, string href)
    {
        var link = CreateStyleLink(href);
        root.AppendChild(link);
        return link;
    }

    /// <summary>
    /// Creates a <c>&lt;link rel="stylesheet"&gt;</c> for <paramref name="href"/> and appends it to the
    /// document head (the light-DOM equivalent). Returns the link element.
    /// </summary>
    public Element AttachStyleSheet(Document document, string href)
    {
        var link = CreateStyleLink(href);
        using var head = document.Head!;
        head.AppendChild(link);
        return link;
    }

    Element CreateStyleLink(string href)
    {
        var link = _document.CreateElement("link");
        link.SetAttribute("rel", "stylesheet");
        link.SetAttribute("href", href);
        return link;
    }

    // ─────────────────────────────────────────────────── batch handling ──

    /// <inheritdoc/>
    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
    {
        _applyingBatch++;
        try { ApplyBatch(renderBatch); }
        finally { _applyingBatch--; }

        // The DOM now reflects this batch - notify after-render subscribers (services can hook here).
        var firstRender = !_hasRendered;
        _hasRendered = true;
        RaiseAfterRender(firstRender);

        // Events the browser fired WHILE this batch was applied (removing a focused input with an edited value fires its
        // `change` during removeChild): dispatched now that the batch is done, as Blazor WebAssembly queues a JS call that
        // arrives during a render. The returned task keeps the base renderer from dropping the handler ids this batch
        // disposed until they ran (it removes them when this task completes), so a removed element's handler still gets
        // the event it fired while in the page (Blazor parity, measured: SpawnGen's Enter-to-rename input lost its change).
        if (_eventsDuringBatch is null || _applyingBatch > 0) return Task.CompletedTask;
        var queued = _eventsDuringBatch;
        _eventsDuringBatch = null;
        return DispatchEventsFiredDuringBatchAsync(queued);
    }

    int _applyingBatch;
    List<(EventListenerRegistration Registration, ulong HandlerIdAtFire, EventArgs Args)>? _eventsDuringBatch;

    async Task DispatchEventsFiredDuringBatchAsync(List<(EventListenerRegistration Registration, ulong HandlerIdAtFire, EventArgs Args)> queued)
    {
        // out of the render queue's call stack first: a dispatch renders, and the render that queued these is still unwinding
        await Task.Yield();
        foreach (var (registration, handlerIdAtFire, args) in queued)
            await DispatchToComponentAsync(registration, args, handlerIdAtFire);
    }

    void ApplyBatch(in RenderBatch renderBatch)
    {
        var frames = renderBatch.ReferenceFrames.Array;

        var updated = renderBatch.UpdatedComponents;
        for (var i = 0; i < updated.Count; i++)
        {
            var diff = updated.Array[i];
            UpdateComponent(diff.ComponentId, diff.Edits, frames);
        }

        var disposedComponents = renderBatch.DisposedComponentIDs;
        for (var i = 0; i < disposedComponents.Count; i++)
        {
            _componentLocations.Remove(disposedComponents.Array[i]);
        }

        // DisposedEventHandlerIDs need no action: our listeners are keyed by (element, eventName), are disposed when
        // the element leaves the tree, and read their CURRENT handler id at dispatch time (DispatchToComponentAsync).
        // The one exception, an event fired while this batch was applied, is dispatched by UpdateDisplayAsync.
    }

    void RaiseAfterRender(bool firstRender)
    {
        // Runs on the Dispatcher (UpdateDisplayAsync is dispatched), so handlers may touch component state.
        var sync = OnAfterRender;
        if (sync != null)
        {
            try { sync(firstRender); }
            catch (Exception ex) { HandleException(ex); }
        }
        var asyncHandler = OnAfterRenderAsync;
        if (asyncHandler != null)
        {
            // Fire-and-forget each async handler so a long-running one (e.g. a network round-trip) does
            // NOT block the render pipeline; faults are observed and routed to the renderer's handler.
            foreach (Func<bool, Task> d in asyncHandler.GetInvocationList())
                _ = InvokeAfterRenderAsync(d, firstRender);
        }
    }

    async Task InvokeAfterRenderAsync(Func<bool, Task> handler, bool firstRender)
    {
        try { await handler(firstRender); }
        catch (Exception ex) { HandleException(ex); }
    }

    void UpdateComponent(int componentId, ArrayBuilderSegment<RenderTreeEdit> edits, RenderTreeFrame[] frames)
    {
        var element = _componentLocations[componentId];

        if (_clearOnFirstRender.Remove(element))
        {
            EmptyLogicalElement(element);
            if (element.Node is Comment comment) comment.TextContent = "!";
            // A root mounted into an ELEMENT replaces what the element held, as Blazor's renderer does (it adopts the
            // host's existing nodes as logical children at attach and empties them here): the usual
            // <div id="app"><div class="boot">Loading...</div></div> placeholder stayed above the app and pushed it down
            // (Lore, SpawnGen Studio: every coordinate-based UI drive missed by 27 px). A SHADOW ROOT is not cleared: the
            // mount creates it and it holds only the renderer's shared stylesheet links (MountRootComponentAsync).
            if (element.Parent is null && element.Node.NodeType == 1)   // ELEMENT_NODE
            {
                using var host = element.Node.JSRefAs<Element>();
                host.ReplaceChildren();
            }
        }

        // Blazor's updateComponent: an edit that moves or removes nodes can take focus away from the element that had
        // it (a keyed row reordered under the cursor), so the focused element of this component's root (document or
        // shadow root) is focused again when the edits moved it. Only edits that move or remove nodes can do that, so
        // an update of text or attributes (every keystroke) costs no interop here.
        Node? root = null;
        Element? focusedBefore = null;
        if (MayMoveNodes(edits))
        {
            root = element.Node.GetRootNode();
            focusedBefore = ActiveElementOf(root);
        }
        try
        {
            ApplyEdits(componentId, element, 0, edits, frames);
            if (focusedBefore is not null && root is not null)
            {
                using var focusedAfter = ActiveElementOf(root);
                if (focusedAfter is null || !focusedAfter.IsSameNode(focusedBefore))
                {
                    using var again = focusedBefore.JSRefAs<HTMLElement>();
                    again.Focus();
                }
            }
        }
        finally
        {
            focusedBefore?.Dispose();
            root?.Dispose();
        }
    }

    static bool MayMoveNodes(ArrayBuilderSegment<RenderTreeEdit> edits)
    {
        for (var i = 0; i < edits.Count; i++)
        {
            switch (edits[i].Type)
            {
                case RenderTreeEditType.PrependFrame:
                case RenderTreeEditType.RemoveFrame:
                case RenderTreeEditType.PermutationListEntry:
                case RenderTreeEditType.UpdateMarkup:
                    return true;
            }
        }
        return false;
    }

    /// <summary>The focused element of a document or shadow root, or null.</summary>
    static Element? ActiveElementOf(Node root)
    {
        switch (root.NodeType)
        {
            case 9: { using var document = root.JSRefAs<Document>(); return document.ActiveElement; }      // DOCUMENT_NODE
            case 11: { using var shadow = root.JSRefAs<ShadowRoot>(); return shadow.ActiveElement; }       // DOCUMENT_FRAGMENT_NODE (a shadow root)
            default: return null;                                                                         // detached: nothing focused here
        }
    }

    // ─────────────────────────────────────────────────────── applyEdits ──

    void ApplyEdits(int componentId, LogicalElement parentAtStart, int childIndex,
        ArrayBuilderSegment<RenderTreeEdit> edits, RenderTreeFrame[] frames)
    {
        var parent = parentAtStart;
        var currentDepth = 0;
        var childIndexAtCurrentDepth = childIndex;
        List<(int fromSiblingIndex, int toSiblingIndex)>? permutationList = null;

        for (var editIndex = 0; editIndex < edits.Count; editIndex++)
        {
            var edit = edits[editIndex];
            switch (edit.Type)
            {
                case RenderTreeEditType.PrependFrame:
                    {
                        var frameIndex = edit.ReferenceFrameIndex;
                        var frame = frames[frameIndex];
                        var siblingIndex = edit.SiblingIndex;
                        InsertFrame(componentId, parent, childIndexAtCurrentDepth + siblingIndex, frames, frame, frameIndex);
                        break;
                    }
                case RenderTreeEditType.RemoveFrame:
                    {
                        RemoveLogicalChild(parent, childIndexAtCurrentDepth + edit.SiblingIndex);
                        break;
                    }
                case RenderTreeEditType.SetAttribute:
                    {
                        var frame = frames[edit.ReferenceFrameIndex];
                        var target = GetLogicalChild(parent, childIndexAtCurrentDepth + edit.SiblingIndex);
                        if (target.Node is Element)
                            ApplyAttribute(componentId, target, frame);
                        else
                            throw new InvalidOperationException("Cannot set attribute on non-element child");
                        break;
                    }
                case RenderTreeEditType.RemoveAttribute:
                    {
                        var target = GetLogicalChild(parent, childIndexAtCurrentDepth + edit.SiblingIndex);
                        if (target.Node is Element)
                            SetOrRemoveAttributeOrProperty(target, edit.RemovedAttributeName!, null);
                        else
                            throw new InvalidOperationException("Cannot remove attribute from non-element child");
                        break;
                    }
                case RenderTreeEditType.UpdateText:
                    {
                        var frame = frames[edit.ReferenceFrameIndex];
                        var textLogical = GetLogicalChild(parent, childIndexAtCurrentDepth + edit.SiblingIndex);
                        if (textLogical.Node is Text)
                            textLogical.Node.TextContent = frame.TextContent;
                        else
                            throw new InvalidOperationException("Cannot set text content on non-text child");
                        break;
                    }
                case RenderTreeEditType.UpdateMarkup:
                    {
                        var frame = frames[edit.ReferenceFrameIndex];
                        var siblingIndex = childIndexAtCurrentDepth + edit.SiblingIndex;
                        RemoveLogicalChild(parent, siblingIndex);
                        InsertMarkup(parent, siblingIndex, frame);
                        break;
                    }
                case RenderTreeEditType.StepIn:
                    {
                        parent = GetLogicalChild(parent, childIndexAtCurrentDepth + edit.SiblingIndex);
                        currentDepth++;
                        childIndexAtCurrentDepth = 0;
                        break;
                    }
                case RenderTreeEditType.StepOut:
                    {
                        parent = parent.Parent!;
                        currentDepth--;
                        childIndexAtCurrentDepth = currentDepth == 0 ? childIndex : 0;
                        break;
                    }
                case RenderTreeEditType.PermutationListEntry:
                    {
                        permutationList ??= new();
                        permutationList.Add((childIndexAtCurrentDepth + edit.SiblingIndex,
                                             childIndexAtCurrentDepth + edit.MoveToSiblingIndex));
                        break;
                    }
                case RenderTreeEditType.PermutationListEnd:
                    {
                        PermuteLogicalChildren(parent, permutationList!);
                        permutationList = null;
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unknown edit type: {edit.Type}");
            }
        }
    }

    // ───────────────────────────────────────────────────── frame insert ──

    int InsertFrame(int componentId, LogicalElement parent, int childIndex, RenderTreeFrame[] frames,
        RenderTreeFrame frame, int frameIndex)
    {
        switch (frame.FrameType)
        {
            case RenderTreeFrameType.Element:
                InsertElement(componentId, parent, childIndex, frames, frame, frameIndex);
                return 1;
            case RenderTreeFrameType.Text:
                InsertText(parent, childIndex, frame);
                return 1;
            case RenderTreeFrameType.Attribute:
                throw new InvalidOperationException("Attribute frames should only be leading children of element frames.");
            case RenderTreeFrameType.Component:
                InsertComponent(parent, childIndex, frame);
                return 1;
            case RenderTreeFrameType.Region:
                return InsertFrameRange(componentId, parent, childIndex, frames, frameIndex + 1, frameIndex + SubtreeLength(frame));
            case RenderTreeFrameType.ElementReferenceCapture:
                if (parent.Node is Element)
                {
                    // The framework has already generated this id and set the component's ElementReference
                    // field (RenderTreeDiffBuilder.InitializeNewElementReferenceCaptureFrame, before this
                    // batch reached us). Record the id -> node mapping so the component can resolve it.
                    parent.ElementReferenceCaptureId = frame.ElementReferenceCaptureId;
                    _refCaptures[frame.ElementReferenceCaptureId] = parent;
                    return 0;
                }
                throw new InvalidOperationException("Reference capture frames can only be children of element frames.");
            case RenderTreeFrameType.Markup:
                InsertMarkup(parent, childIndex, frame);
                return 1;
            case RenderTreeFrameType.NamedEvent:
                return 0;
            default:
                throw new InvalidOperationException($"Unknown frame type: {frame.FrameType}");
        }
    }

    int InsertFrameRange(int componentId, LogicalElement parent, int childIndex, RenderTreeFrame[] frames,
        int startIndex, int endIndexExcl)
    {
        var origChildIndex = childIndex;
        for (var index = startIndex; index < endIndexExcl; index++)
        {
            var frame = frames[index];
            var inserted = InsertFrame(componentId, parent, childIndex, frames, frame, index);
            childIndex += inserted;
            index += CountDescendantFrames(frame);
        }
        return childIndex - origChildIndex;
    }

    void InsertElement(int componentId, LogicalElement parent, int childIndex, RenderTreeFrame[] frames,
        RenderTreeFrame frame, int frameIndex)
    {
        var tagName = frame.ElementName;
        // An <svg> opens the SVG namespace and a <math> opens MathML; anything inside one stays in it.
        // Inherited from the parent rather than asked of the DOM - see LogicalElement.ChildNamespace for
        // the defect that came of asking.
        //
        // Order matters and matches Blazor's (Web.JS BrowserRenderer.ts):
        //   tagName === 'svg'  || isSvgElement(parent)    -> SVG
        //   tagName === 'math' || isMathMLElement(parent)  -> MathML
        //   else                                           -> HTML
        // so a <math> nested inside an <svg> stays SVG, exactly as it does there.
        var elementNs =
            tagName == "svg" || parent.ChildNamespace == ElementNamespace.Svg ? ElementNamespace.Svg :
            tagName == "math" || parent.ChildNamespace == ElementNamespace.MathML ? ElementNamespace.MathML :
            ElementNamespace.Html;
        Element dom = elementNs switch
        {
            ElementNamespace.Svg => _document.CreateElementNS(SvgNamespace, tagName),
            ElementNamespace.MathML => _document.CreateElementNS(MathMLNamespace, tagName),
            _ => _document.CreateElement(tagName),
        };

        // What CHILDREN inherit, which is not the same question as this element's own namespace.
        //
        // 🔴 <foreignObject> STOPS PROPAGATION; IT IS NOT ITSELF EXEMPT. Blazor's rule (Web.JS
        // LogicalElements.ts) tests the PARENT - `closest.namespaceURI === SVG && closest.tagName !==
        // 'foreignObject'` - so a <foreignObject> whose parent is an <svg> is created in the SVG namespace
        // like any other SVG child, and only its CONTENT re-enters HTML. Excluding it from its own
        // namespace instead put the element itself in XHTML, where it is an unknown element that lays out
        // nothing and clips nothing. Guard: SvgNamespaceTests.ForeignObjectReEntersHtmlNamespaceTest.
        //
        // ⚠️ MathML has NO equivalent exemption here, matching Blazor: isMathMLElement() tests only the
        // namespace. The real MathML escape into HTML is <annotation-xml encoding="text/html">, which
        // neither renderer implements.
        var childNs = elementNs == ElementNamespace.Svg
            && string.Equals(tagName, "foreignObject", StringComparison.Ordinal)
                ? ElementNamespace.Html
                : elementNs;
        var newElement = new LogicalElement
        {
            Node = dom,
            ChildNamespace = childNs,
            TagName = elementNs == ElementNamespace.Html ? tagName : null,
        };

        var inserted = false;
        var descendantsEndIndexExcl = frameIndex + SubtreeLength(frame);
        for (var descendantIndex = frameIndex + 1; descendantIndex < descendantsEndIndexExcl; descendantIndex++)
        {
            var descendantFrame = frames[descendantIndex];
            if (descendantFrame.FrameType == RenderTreeFrameType.Attribute)
            {
                ApplyAttribute(componentId, newElement, descendantFrame);
            }
            else
            {
                // Leading attributes done; insert the element then its children in one pass.
                InsertLogicalChild(newElement, parent, childIndex);
                inserted = true;
                InsertFrameRange(componentId, newElement, 0, frames, descendantIndex, descendantsEndIndexExcl);
                break;
            }
        }

        if (!inserted) InsertLogicalChild(newElement, parent, childIndex);

        // The element and its whole subtree are in place: apply a deferred 'value' (Blazor's BrowserRenderer.insertElement).
        //   <option>: its <select> may be waiting for exactly this option (a value set before the option existed).
        //   <select>: its options are in now (also when they came as one markup block), so the value can match one.
        //   <input>:  after every attribute, so a range input's own min/max are in place before its value.
        if (newElement.IsTag("option"))
            TrySetSelectValueFromOption(newElement);
        else if (newElement.HasDeferredValue)
            ApplyElementValue(newElement, newElement.DeferredValue);
    }

    void InsertText(LogicalElement parent, int childIndex, RenderTreeFrame textFrame)
    {
        var textNode = _document.CreateTextNode(textFrame.TextContent);
        InsertLogicalChild(new LogicalElement { Node = textNode }, parent, childIndex);
    }

    void InsertComponent(LogicalElement parent, int childIndex, RenderTreeFrame frame)
    {
        var container = CreateAndInsertLogicalContainer(parent, childIndex);
        _componentLocations[frame.ComponentId] = container;
    }

    void InsertMarkup(LogicalElement parent, int childIndex, RenderTreeFrame markupFrame)
    {
        var container = CreateAndInsertLogicalContainer(parent, childIndex);

        // Parse the raw markup into detached nodes through a <template>, then adopt them by appendChild.
        //
        // A <template>'s content is parsed in the HTML "template" insertion mode, which keeps head-only
        // elements - <style>, <script>, <link>, <meta>, <title> - as children in source order. Parsing the
        // same string as a full text/html document (the old DOMParser path) instead hoists those into the
        // document <head>; reading only <body> then dropped them, so a component whose static markup was a
        // <style> block rendered as an empty <!--!--> container with no styles. This mirrors Blazor's own
        // BrowserRenderer, which also parses markup via a <template>.
        // 🔴 A <template> PARSES IN THE HTML NAMESPACE, so markup destined for an <svg> subtree must not go
        // through one. The Razor compiler coalesces every fully static element run into a single Markup
        // frame, so in a component like UiIcon - dynamic attributes on the <svg>, static geometry inside it
        // - the <svg> arrives as an element frame (namespaced correctly by InsertElement) while every
        // <polygon>/<rect>/<path> child arrives HERE. Parsed as HTML they become HTMLUnknownElements that
        // carry the right tag name and the right CSS and draw NOTHING, which is exactly the empty-box
        // symptom the element-frame fix alone did not cure.
        //
        // The fix is Blazor's: parse in a context element that is already in the target namespace, so the
        // HTML fragment parser runs in foreign-content mode. Blazor uses a <g> (Web.JS BrowserRenderer.ts:
        // `document.createElementNS('http://www.w3.org/2000/svg', 'g')`), and a <g> rather than an <svg> is
        // deliberate - an <svg> context would re-open the namespace for nested content instead of
        // continuing the one we are already in. Guards:
        // SvgNamespaceTests.StaticMarkupChildOfSvgIsInSvgNamespaceTest / UiIconGeometryIsInSvgNamespaceTest.
        //
        // ⚠️ Created per call rather than cached like Blazor's shared parse elements: a cached JS object
        // here would be a SpawnJS slot nothing collects and this renderer has no Dispose to release it in.
        if (container.ChildNamespace != ElementNamespace.Html)
        {
            // Blazor's context elements exactly: svg:g and mathml:mrow. A <g>/<mrow> rather than an
            // <svg>/<math> is deliberate - the outer element would RE-OPEN the namespace for nested
            // content instead of continuing the one already in effect.
            var (ns, contextTag) = container.ChildNamespace == ElementNamespace.Svg
                ? (SvgNamespace, "g")
                : (MathMLNamespace, "mrow");
            using var parseContext = _document.CreateElementNS(ns, contextTag);
            SetMarkup(parseContext, markupFrame.MarkupContent);
            AdoptParsedChildren(parseContext, container);
            return;
        }

        using var template = _document.CreateElement<HTMLTemplateElement>("template");
        SetMarkup(template, markupFrame.MarkupContent);
        using var content = template.Content;
        ActivateScripts(content, markupFrame.MarkupContent);
        AdoptParsedChildren(content, container);
    }

    /// <summary>
    /// Blazor's <c>insertMarkup</c>: a <c>&lt;script&gt;</c> parsed through a template is inert, so each one is replaced by
    /// a new script element with the same text and attributes, which the browser runs when it is inserted. On a page that
    /// enforces Trusted Types the scripts stay inert: running them there would need a createScript policy, which would
    /// defeat the page's protection (Blazor's own code would throw there).
    /// </summary>
    void ActivateScripts(DocumentFragment content, string markup)
    {
        if (_markupScriptsBlocked || markup.IndexOf("<script", StringComparison.OrdinalIgnoreCase) < 0) return;   // no interop without one
        using var scripts = content.QuerySelectorAll<HTMLScriptElement>("script");
        var count = scripts.Length;
        for (var i = 0; i < count; i++)
        {
            using var inert = scripts.Item(i);
            using var live = _document.CreateElement<HTMLScriptElement>("script");
            // ⚠️ A page ENFORCING Trusted Types refuses a plain string here (TypeError). Chrome exposes window.trustedTypes
            // on every page, enforced or not, so support cannot tell; the assignment itself is the test. Refused: this
            // and every later markup script stay inert (logged once), instead of widening the page's policy to scripts.
            try { live.TextContent = inert.TextContent; }
            catch (Exception ex)
            {
                _markupScriptsBlocked = true;
                Console.WriteLine($"SpawnDomRenderer: <script> elements in markup stay inert on this page (Trusted Types refused their text): {ex.Message}");
                return;
            }
            foreach (var name in inert.GetAttributeNames())
                live.SetAttribute(name, inert.GetAttribute(name) ?? "");
            using var parent = inert.ParentNode;
            using var replaced = parent!.ReplaceChild(live, inert);
        }
    }

    /// <summary>Set once a Trusted Types enforcing page refused a markup script's text (see <see cref="ActivateScripts"/>).</summary>
    bool _markupScriptsBlocked;

    /// <summary>
    /// Moves every parsed node out of <paramref name="parsed"/> and into <paramref name="container"/> as
    /// logical children, in source order. Reads <c>FirstChild</c> each time because
    /// <see cref="InsertLogicalChild"/> physically removes the node it takes.
    /// </summary>
    void AdoptParsedChildren(Node parsed, LogicalElement container)
    {
        var logicalSiblingIndex = 0;
        while (true)
        {
            var first = parsed.FirstChild;
            if (first is null) break;
            InsertLogicalChild(new LogicalElement { Node = first, ChildNamespace = container.ChildNamespace }, container,
                logicalSiblingIndex++);
        }
    }

    /// <summary>
    /// Sets a parse context element's markup, Trusted Types safe. innerHTML is a Trusted Types injection sink:
    /// on a page that enforces Trusted Types the raw string is refused, so the markup goes through a policy
    /// that produces a <see cref="TrustedHTML"/> first; on every other page the raw string is set directly.
    /// </summary>
    /// <param name="context">
    /// The element whose <c>innerHTML</c> parses the markup. Its namespace selects the fragment parsing mode,
    /// so this is an <c>&lt;svg:g&gt;</c> for SVG content and a <c>&lt;template&gt;</c> otherwise - see
    /// <see cref="InsertMarkup"/>.
    /// </param>
    /// <param name="markup">The raw markup to parse.</param>
    void SetMarkup(Element context, string markup)
    {
        var policy = GetMarkupPolicy();
        if (policy is null) { context.InnerHTML = markup; return; }
        using var trusted = policy.CreateHTML(markup);
        context.SetInnerHTML(trusted);
    }

    /// <summary>
    /// The Trusted Type policy used to approve markup for a template's <c>innerHTML</c>, or null when the page
    /// does not enforce Trusted Types (the common case - the raw-string assignment works there). Resolved once
    /// and cached: the browser support and CSP do not change over the renderer's life.
    /// </summary>
    TrustedTypePolicy? GetMarkupPolicy()
    {
        if (_markupPolicyResolved) return _markupPolicy;
        _markupPolicyResolved = true;

        using var factory = _js.Get<TrustedTypePolicyFactory?>("trustedTypes");
        if (factory is null) return null; // no Trusted Types (hackaday, a normal window, most workers)

        // Identity createHTML: the output feeds an INERT <template>'s content fragment (no script runs, no
        // live DOM until the nodes are adopted), and the markup is the app's OWN first-party component output,
        // so passing it through unchanged is safe. A Callback (never `new Function`) because a page enforcing
        // Trusted Types usually also blocks unsafe-eval, which would refuse an eval-built function.
        _markupCreateHtml = Callback.Create<string, string>(s => s);
        try
        {
            _markupPolicy = factory.CreatePolicy("spawndev-razorrenderer",
                new TrustedTypePolicyOptions { CreateHTML = _markupCreateHtml });
        }
        catch (Exception ex)
        {
            // A restrictive `trusted-types` CSP allowlist that omits our policy name lands here. Fail loud
            // with an actionable message rather than the silent, half-mutated DOM this used to cause.
            _js.LogError($"[SpawnDomRenderer] Trusted Types is enforced but policy 'spawndev-razorrenderer' could not be created (the page's CSP trusted-types allowlist may block it). Markup will not render on this page. {ex.Message}");
            _markupCreateHtml.Dispose();
            _markupCreateHtml = null;
        }
        return _markupPolicy;
    }

    // ────────────────────────────────────────────────────── attributes ──

    void ApplyAttribute(int componentId, LogicalElement element, RenderTreeFrame attributeFrame)
    {
        var attributeName = attributeFrame.AttributeName;
        var eventHandlerId = attributeFrame.AttributeEventHandlerId;

        // @on{event}:preventDefault / :stopPropagation compile to these attribute frames. They configure the event
        // listener and are never markup: written as attributes they did nothing, so the default action still ran.
        if (attributeName.StartsWith(InternalAttributePrefix, StringComparison.Ordinal))
        {
            ApplyEventFlag(element, attributeName, attributeFrame.AttributeValue);
            return;
        }

        if (eventHandlerId != 0)
        {
            SetListener(element, StripOnPrefix(attributeName), eventHandlerId, componentId);
            return;
        }

        SetOrRemoveAttributeOrProperty(element, attributeName, attributeFrame.AttributeValue);
    }

    void SetOrRemoveAttributeOrProperty(LogicalElement element, string name, object? valueOrNullToRemove)
    {
        if (name.StartsWith(InternalAttributePrefix, StringComparison.Ordinal))
        {
            ApplyEventFlag(element, name, valueOrNullToRemove);
            return;
        }

        // Removing an event handler: drop the live DOM listener we own (kept while an event flag still needs it).
        if (valueOrNullToRemove is null && IsOnEventName(name)
            && element.EventListeners is not null && element.EventListeners.TryGetValue(StripOnPrefix(name), out var registration))
        {
            registration.HandlerId = 0;
            if (registration.Idle) RemoveListener(element, StripOnPrefix(name));
            return;
        }

        if (TryApplySpecialProperty(element, name, valueOrNullToRemove)) return;

        var el = (Element)element.Node;
        switch (valueOrNullToRemove)
        {
            case null:
                el.RemoveAttribute(name);
                break;
            case bool b:
                if (b) el.SetAttribute(name, ""); else el.RemoveAttribute(name);
                break;
            default:
                el.SetAttribute(name, valueOrNullToRemove.ToString()!);
                break;
        }
    }

    /// <summary>
    /// Applies attributes that must be set as live DOM <em>properties</em> rather than markup attributes
    /// (so <c>@bind</c> reflects visually and reads back correctly). Mirrors Blazor's BrowserRenderer
    /// (<c>tryApplyValueProperty</c> / <c>tryApplyCheckedProperty</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>value</b>, as in Blazor:</para>
    /// <list type="bullet">
    /// <item><c>input</c> / <c>select</c> / <c>textarea</c>: the live <c>value</c> property, set now AND kept
    /// (<see cref="LogicalElement.DeferredValue"/>) to be set again when the element is complete. A <c>select</c>
    /// receives its value before its options exist (attributes are applied before children are inserted), and the
    /// browser drops a value no option matches: without this a bound <c>select</c> showed its first option on the
    /// first render (Lore, SpawnGen Studio, 2026-12-10).</item>
    /// <item><c>option</c>: the <c>value</c> attribute, then the <c>select</c> it belongs to takes it if it was
    /// waiting for it (an option's value changed in the same render as the select's).</item>
    /// <item>any other element: an ordinary attribute (<c>&lt;button value&gt;</c>, <c>&lt;li value&gt;</c>, ...).</item>
    /// </list>
    /// <para>A <c>&lt;select multiple&gt;</c> takes its value as a JSON array (what <c>@bind</c> to an array produces)
    /// and selects each option whose value is in it; whether the select is multiple is read from the live element
    /// each time the value is applied, so a <c>multiple</c> attribute after <c>@bind</c> in the markup is honoured (Blazor
    /// decides when the value attribute is applied). An <c>&lt;input type="time"&gt;</c> /
    /// <c>"datetime-local"</c> drops zero seconds as Blazor does (<c>normalizeInputValue</c>).</para>
    /// <para><b>checked</b>: the live property on an <c>&lt;input&gt;</c>; an attribute on anything else, as in Blazor.</para>
    /// </remarks>
    bool TryApplySpecialProperty(LogicalElement element, string name, object? value)
    {
        switch (name)
        {
            case "value":
                {
                    // A literal value="" arrives as true (Razor compiles it to AddAttribute(n, "value")). It is empty, not "True": Blazor reads the value with
                    // readStringField(..., true), which makes "" of true and null of false (blazor.webassembly.js 9.0.0 to 10.0.16, read by Worf 2026-12-29).
                    var text = value switch { null or false => null, true => "", string s => s, _ => value.ToString() };
                    if (element.IsTag("option"))
                    {
                        var option = (Element)element.Node;
                        if (text is null) option.RemoveAttribute("value"); else option.SetAttribute("value", text);
                        TrySetSelectValueFromOption(element);
                        return true;
                    }
                    if (element.IsTag("input") || element.IsTag("select") || element.IsTag("textarea"))
                    {
                        if (text is not null && element.IsTag("input")) text = NormalizeInputValue(element, text);
                        element.DeferredValue = text;
                        element.HasDeferredValue = true;
                        ApplyElementValue(element, text);
                        return true;
                    }
                    return false;
                }
            case "checked":
                {
                    if (!element.IsTag("input")) return false;
                    using var input = element.Node.JSRefAs<HTMLInputElement>();
                    input.Checked = value is bool b ? b : value is not null;
                    return true;
                }
            default:
                return false;
        }
    }

    /// <summary>Sets the live value of an input, select or textarea; a <c>&lt;select multiple&gt;</c> selects each option
    /// whose value is in <paramref name="value"/> (a JSON array).</summary>
    static void ApplyElementValue(LogicalElement element, string? value)
    {
        if (element.IsTag("select"))
        {
            using var select = element.Node.JSRefAs<HTMLSelectElement>();
            if (!select.Multiple) { select.Value = value ?? ""; return; }
            var wanted = ParseMultipleValue(value);
            using var options = select.Options;
            var count = options.Length;
            for (var i = 0; i < count; i++)
            {
                using var option = options.Item<HTMLOptionElement>(i);
                if (option is not null) option.Selected = wanted.Contains(option.Value);
            }
            return;
        }
        if (element.IsTag("textarea"))
        {
            using var textarea = element.Node.JSRefAs<HTMLTextAreaElement>();
            textarea.Value = value ?? "";
            return;
        }
        using var input = element.Node.JSRefAs<HTMLInputElement>();
        input.Value = value ?? "";
    }

    /// <summary>
    /// The values of a <c>&lt;select multiple&gt;</c>'s bound value: a JSON array (strings, or numbers bound from an
    /// int[] etc., compared by their text), or a single plain value when it is not an array.
    /// </summary>
    internal static HashSet<string> ParseMultipleValue(string? value)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(value)) return set;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(value);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                    set.Add(item.ValueKind == System.Text.Json.JsonValueKind.String ? item.GetString()! : item.GetRawText());
                return set;
            }
        }
        catch (System.Text.Json.JsonException) { }
        set.Add(value);
        return set;
    }

    /// <summary>
    /// Blazor's <c>normalizeInputValue</c>: a time "HH:mm:ss" / datetime-local "yyyy-MM-ddTHH:mm:ss" drops its seconds
    /// when they are zero or the input has no <c>step</c> (an input without one shows minutes only).
    /// </summary>
    static string NormalizeInputValue(LogicalElement element, string value)
    {
        if (value.Length != 8 && value.Length != 19) return value;   // only these two shapes can change: no interop otherwise
        var el = (Element)element.Node;
        var type = el.GetAttribute("type");
        var keepLength = type switch { "time" => 8, "datetime-local" => 19, _ => 0 };
        if (keepLength == 0 || value.Length != keepLength) return value;
        if (!value.EndsWith("00", StringComparison.Ordinal) && el.HasAttribute("step")) return value;
        return value.Substring(0, keepLength - 3);
    }

    /// <summary>
    /// An <c>&lt;option&gt;</c> was inserted or its value changed: when the <c>&lt;select&gt;</c> it belongs to is
    /// waiting for this value (Blazor's <c>trySetSelectValueFromOptionElement</c>), select it now. An option not yet in
    /// the tree has no select; this runs again once it is inserted.
    /// </summary>
    static void TrySetSelectValueFromOption(LogicalElement option)
    {
        var select = option.Parent;
        while (select is not null && !select.IsTag("select")) select = select.Parent;
        if (select is null || !select.HasDeferredValue) return;
        using var selectEl = select.Node.JSRefAs<HTMLSelectElement>();
        using var optionEl = option.Node.JSRefAs<HTMLOptionElement>();
        var optionValue = optionEl.Value ?? "";   // an option without a value attribute is valued by its text
        if (selectEl.Multiple)
        {
            // as Blazor: each option takes its own selected state from the array; the select keeps it for later options
            optionEl.Selected = ParseMultipleValue(select.DeferredValue).Contains(optionValue);
            return;
        }
        if (select.DeferredValue is null || !string.Equals(select.DeferredValue, optionValue, StringComparison.Ordinal)) return;
        selectEl.Value = optionValue;
        select.HasDeferredValue = false;
        select.DeferredValue = null;
    }

    // ──────────────────────────────────────────────────────── events ──

    void SetListener(LogicalElement element, string eventName, ulong handlerId, int componentId)
    {
        // Reuses the one live DOM listener when there is one; just rebinds the handler id.
        EnsureListener(element, eventName).HandlerId = handlerId;
    }

    EventListenerRegistration EnsureListener(LogicalElement element, string eventName)
    {
        element.EventListeners ??= new();
        if (element.EventListeners.TryGetValue(eventName, out var existing)) return existing;
        var registration = new EventListenerRegistration { Callback = null!, EventName = eventName };
        var callback = Callback.Create<Event>(ev => OnDomEvent(registration, eventName, ev));
        registration.Callback = callback;
        element.EventListeners[eventName] = registration;
        ((Element)element.Node).AddEventListener(eventName, callback);
        return registration;
    }

    const string InternalAttributePrefix = "__internal_";
    const string PreventDefaultAttributePrefix = "__internal_preventDefault_";
    const string StopPropagationAttributePrefix = "__internal_stopPropagation_";

    /// <summary>
    /// <c>@on{event}:preventDefault[="bool"]</c> / <c>:stopPropagation</c>: Razor emits an attribute named
    /// <c>__internal_preventDefault_on{event}</c> (Blazor's RenderTreeBuilder.AddEventPreventDefaultAttribute), true to
    /// set, removed (or false) to clear. A flag works with or without a handler on the element, as in Blazor: a
    /// flag-only element gets a listener that only applies it.
    /// </summary>
    void ApplyEventFlag(LogicalElement element, string attributeName, object? value)
    {
        bool prevent = attributeName.StartsWith(PreventDefaultAttributePrefix, StringComparison.Ordinal);
        if (!prevent && !attributeName.StartsWith(StopPropagationAttributePrefix, StringComparison.Ordinal)) return;   // no other internal attribute is markup either
        var eventName = StripOnPrefix(attributeName[(prevent ? PreventDefaultAttributePrefix : StopPropagationAttributePrefix).Length..]);
        bool on = value is bool b ? b : value is not null;
        EventListenerRegistration? registration;
        if (on) registration = EnsureListener(element, eventName);
        else if (element.EventListeners is null || !element.EventListeners.TryGetValue(eventName, out registration)) return;
        if (prevent) registration.PreventDefault = on;
        else registration.StopPropagation = on;
        if (registration.Idle) RemoveListener(element, eventName);
    }

    void RemoveListener(LogicalElement element, string eventName)
    {
        if (element.EventListeners is null || !element.EventListeners.Remove(eventName, out var reg)) return;
        reg.HandlerId = 0; // see DispatchToComponentAsync
        ((Element)element.Node).RemoveEventListener(eventName, reg.Callback);
        reg.Callback.Dispose();
    }

    void OnDomEvent(EventListenerRegistration registration, string eventName, Event ev)
    {
        // Synchronously, inside the browser's dispatch: preventDefault after an await would be too late.
        if (registration.PreventDefault) ev.PreventDefault();
        if (registration.StopPropagation) ev.StopPropagation();
        if (registration.HandlerId == 0) return;
        var args = WebEventArgsFactory.Create(eventName, ev);
        if (_applyingBatch > 0)
        {
            // fired by a DOM change this renderer is making (see UpdateDisplayAsync): dispatching now would re-enter the render
            (_eventsDuringBatch ??= new()).Add((registration, registration.HandlerId, args));
            return;
        }
        _ = DispatchToComponentAsync(registration, args);
    }

    async Task DispatchToComponentAsync(EventListenerRegistration registration, EventArgs eventArgs, ulong handlerIdIfRemoved = 0)
    {
        try
        {
            // The DOM event callback runs off the renderer's Dispatcher; marshal onto it before dispatching
            // (which mutates component state and triggers a re-render).
            //
            // 🔴 Read the handler id when the dispatch RUNS, not when the event fired. The dispatch can queue behind
            // work already waiting on the Dispatcher (an app's async loop leaves its continuations there); if that
            // work re-renders and gives this element a new handler id (any lambda capturing a loop variable or
            // local does, every render), the base renderer drops the old id at once and does NOT map it to the new
            // one for dispatch (its replacement chain is only used for @bind field updates). The old id then
            // threw "There is no event handler associated with this event" and the click was lost (measured: 1 in
            // 20 clicks during re-renders, QueuedEventTests; a real app's panel lost its first click). The
            // listener's current id is the handler the user sees; 0 means the listener went away meanwhile.
            await Dispatcher.InvokeAsync(() =>
            {
                ulong handlerId = registration.HandlerId;
                if (handlerId == 0) handlerId = handlerIdIfRemoved;   // fired while the batch that removed it was applied
                return handlerId == 0 ? Task.CompletedTask : DispatchEventAsync(handlerId, fieldInfo: null, eventArgs: eventArgs);
            });
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
    }

    // ───────────────────────────────────────────── logical tree (port) ──
    // Faithful port of Web.JS LogicalElements.ts, adapted from "the DOM node IS the logical element" to a
    // wrapper class. Physical DOM mutations and the logical child/parent arrays are kept in lockstep.

    LogicalElement CreateAndInsertLogicalContainer(LogicalElement parent, int childIndex)
    {
        var containerComment = _document.CreateComment("!");
        // ⚠️ A comment container is a marker, not an element, so it must PASS THE NAMESPACE THROUGH:
        // a component or a region rendered inside an <svg> puts its content under one of these, and
        // dropping the flag here would make that content HTML again - the same invisible-shape defect,
        // just one level down.
        var container = new LogicalElement { Node = containerComment, ChildNamespace = parent.ChildNamespace };
        InsertLogicalChild(container, parent, childIndex);
        return container;
    }

    void InsertLogicalChild(LogicalElement child, LogicalElement parent, int childIndex)
    {
        // Detach from any existing logical parent first.
        if (child.Parent is not null)
        {
            child.Parent.Children.Remove(child);
            child.Parent = null;
        }

        var siblings = parent.Children;

        // 🔴 NO PASS OVER THE SIBLINGS HERE. This used to "prune siblings whose node was removed out-of-band" by reading
        // every sibling's ParentNode on every insert: one JS crossing and one undisposed wrapper per sibling, so inserting
        // n children cost O(n^2) crossings and wrappers. MEASURED (2026-12-10, ListenerCostTests): first render of 100 /
        // 200 / 400 rows took 118 / 430 / 1510 ms, and 2000 rows exhausted the heap ("Garbage collector could not allocate
        // 155141160u bytes of memory for finalize-ready"). Blazor's renderer does not guard against foreign DOM removal
        // either; a reference node detached out of band falls back to an append (MoveRangeBefore).

        // The physical range to move: a populated container spans [comment .. last descendant]; anything
        // else (the common freshly-created node) is a single node.
        var firstNode = child.Node;
        var lastNode = child.Node is Comment && child.Children.Count > 0
            ? FindLastDomNodeInRange(child)
            : child.Node;

        if (childIndex < siblings.Count)
        {
            var refNode = siblings[childIndex].Node;
            if (!MoveRangeBefore(firstNode, lastNode, refNode))
                AppendRange(firstNode, lastNode, parent);   // the reference node was removed by something else
            siblings.Insert(childIndex, child);
        }
        else
        {
            AppendRange(firstNode, lastNode, parent);
            siblings.Add(child);
        }

        child.Parent = parent;
    }

    void RemoveLogicalChild(LogicalElement parent, int childIndex)
    {
        var child = parent.Children[childIndex];
        parent.Children.RemoveAt(childIndex);
        DetachSubtree(child);
    }

    /// <summary>
    /// Removes a logical child's physical node(s) and disposes every DOM listener we created in its subtree.
    /// For a comment container the logical children are following siblings and are removed individually;
    /// for an element they are physical descendants that leave with the element (but their listeners are
    /// still ours to dispose).
    /// </summary>
    void DetachSubtree(LogicalElement child)
    {
        // The node leaves the page BEFORE its listeners are disposed: removing a focused input with an edited value makes
        // the browser fire `change` on it during removeChild, while it is still in the page, and Blazor delivers that
        // event (SpawnGen's Enter-to-rename input; OnDomEvent queues it until the batch is applied).
        if (child.Node is Comment)
        {
            while (child.Children.Count > 0)
            {
                var grandchild = child.Children[0];
                child.Children.RemoveAt(0);
                DetachSubtree(grandchild);
            }
            child.Node.ParentNode?.RemoveChild(child.Node);
        }
        else
        {
            child.Node.ParentNode?.RemoveChild(child.Node);
            foreach (var grandchild in child.Children) DisposeListenersDeep(grandchild);
            child.Children.Clear();
        }

        DisposeListeners(child);
    }

    void DisposeListeners(LogicalElement element)
    {
        // This element is leaving the tree: forget any captured @ref so a stale id can never resolve to a
        // detached node. Runs before the listener check because a ref-only element has no listeners.
        if (element.ElementReferenceCaptureId is not null)
        {
            _refCaptures.Remove(element.ElementReferenceCaptureId);
            element.ElementReferenceCaptureId = null;
        }

        if (element.EventListeners is null) return;
        foreach (var reg in element.EventListeners.Values)
        {
            reg.HandlerId = 0; // an event still queued for this element is dropped, not sent to a removed handler
            reg.Callback.Dispose();
        }
        element.EventListeners = null;
    }

    void DisposeListenersDeep(LogicalElement element)
    {
        DisposeListeners(element);
        foreach (var child in element.Children) DisposeListenersDeep(child);
    }

    void EmptyLogicalElement(LogicalElement element)
    {
        while (element.Children.Count > 0) RemoveLogicalChild(element, 0);
    }

    static LogicalElement GetLogicalChild(LogicalElement parent, int childIndex) => parent.Children[childIndex];

    static LogicalElement? GetLogicalNextSibling(LogicalElement element)
    {
        var siblings = element.Parent!.Children;
        var index = siblings.IndexOf(element);
        return index >= 0 && index + 1 < siblings.Count ? siblings[index + 1] : null;
    }

    /// <summary>Moves the DOM range [first..last] before <paramref name="refNode"/>; false when the reference node has no
    /// parent (removed out of band). A single node (the common case) costs one crossing and no sibling walk.</summary>
    bool MoveRangeBefore(Node first, Node last, Node refNode)
    {
        using var parentDom = refNode.ParentNode;
        if (parentDom is null) return false;
        if (ReferenceEquals(first, last))
        {
            parentDom.InsertBefore(first, refNode);
            return true;
        }
        var current = first;
        while (current is not null)
        {
            var next = current.NextSibling;
            parentDom.InsertBefore(current, refNode);
            if (current.IsSameNode(last)) break;
            current = next;
        }
        return true;
    }

    void AppendRange(Node first, Node last, LogicalElement parent)
    {
        if (ReferenceEquals(first, last))
        {
            AppendDomNode(first, parent);   // a single node: no NextSibling / IsSameNode crossings
            return;
        }
        var current = first;
        while (current is not null)
        {
            var next = current.NextSibling;
            AppendDomNode(current, parent);
            if (current.IsSameNode(last)) break;
            current = next;
        }
    }

    void AppendDomNode(Node child, LogicalElement parent)
    {
        if (parent.Node is Element || parent.Node is DocumentFragment)
        {
            parent.Node.AppendChild(child);
        }
        else if (parent.Node is Comment)
        {
            var nextSibling = GetLogicalNextSibling(parent);
            if (nextSibling is not null)
            {
                var refNode = nextSibling.Node;
                using var refParent = refNode.ParentNode;
                refParent!.InsertBefore(child, refNode);
            }
            else
            {
                AppendDomNode(child, parent.Parent!);
            }
        }
        else
        {
            throw new InvalidOperationException("Cannot append node: parent is not a valid logical element.");
        }
    }

    Node FindLastDomNodeInRange(LogicalElement element)
    {
        if (element.Node is Element || element.Node is DocumentFragment) return element.Node;

        var nextSibling = GetLogicalNextSibling(element);
        if (nextSibling is not null) return nextSibling.Node.PreviousSibling!;

        var logicalParent = element.Parent!;
        return logicalParent.Node is Element || logicalParent.Node is DocumentFragment
            ? logicalParent.Node.LastChild!
            : FindLastDomNodeInRange(logicalParent);
    }

    void PermuteLogicalChildren(LogicalElement parent, List<(int fromSiblingIndex, int toSiblingIndex)> permutationList)
    {
        var siblings = parent.Children;

        // 1. Snapshot each move's physical range before anything shifts.
        var entries = new PermutationEntry[permutationList.Count];
        for (var i = 0; i < permutationList.Count; i++)
        {
            var (from, to) = permutationList[i];
            var moveStart = siblings[from];
            entries[i] = new PermutationEntry
            {
                FromSiblingIndex = from,
                ToSiblingIndex = to,
                MoveRangeStart = moveStart,
                MoveRangeEnd = FindLastDomNodeInRange(moveStart),
            };
        }

        // 2. Drop a marker comment at each destination.
        foreach (var entry in entries)
        {
            var marker = _document.CreateComment("marker");
            entry.Marker = marker;
            var insertBeforeNode = entry.ToSiblingIndex + 1 < siblings.Count ? siblings[entry.ToSiblingIndex + 1] : null;
            if (insertBeforeNode is not null)
            {
                var refNode = insertBeforeNode.Node;
                refNode.ParentNode!.InsertBefore(marker, refNode);
            }
            else
            {
                AppendDomNode(marker, parent);
            }
        }

        // 3. Move each physical range in front of its marker, then drop the marker.
        foreach (var entry in entries)
        {
            var insertBefore = entry.Marker!;
            var parentDom = insertBefore.ParentNode!;
            var moveEnd = entry.MoveRangeEnd!;
            Node? nextToMove = entry.MoveRangeStart!.Node;
            while (nextToMove is not null)
            {
                var nextNext = nextToMove.NextSibling;
                parentDom.InsertBefore(nextToMove, insertBefore);
                if (nextToMove.IsSameNode(moveEnd)) break;
                nextToMove = nextNext;
            }
            parentDom.RemoveChild(insertBefore);
        }

        // 4. Reorder the logical sibling array to match.
        foreach (var entry in entries)
        {
            siblings[entry.ToSiblingIndex] = entry.MoveRangeStart!;
        }
    }

    static Node GetClosestDomElement(LogicalElement element)
    {
        if (element.Node is Element || element.Node is DocumentFragment) return element.Node;
        if (element.Node is Comment) return element.Node.ParentNode!;
        throw new InvalidOperationException("Not a valid logical element.");
    }

    // ─────────────────────────────────────────────────────────── util ──

    static int SubtreeLength(RenderTreeFrame frame) => frame.FrameType switch
    {
        RenderTreeFrameType.Element => frame.ElementSubtreeLength,
        RenderTreeFrameType.Region => frame.RegionSubtreeLength,
        RenderTreeFrameType.Component => frame.ComponentSubtreeLength,
        _ => 0,
    };

    static int CountDescendantFrames(RenderTreeFrame frame) => frame.FrameType switch
    {
        RenderTreeFrameType.Component => frame.ComponentSubtreeLength - 1,
        RenderTreeFrameType.Element => frame.ElementSubtreeLength - 1,
        RenderTreeFrameType.Region => frame.RegionSubtreeLength - 1,
        _ => 0,
    };

    static bool IsOnEventName(string name) => name.Length > 2 && name[0] == 'o' && name[1] == 'n';

    static string StripOnPrefix(string attributeName)
        => attributeName.StartsWith("on", StringComparison.Ordinal) ? attributeName[2..] : attributeName;

    sealed class PermutationEntry
    {
        public int FromSiblingIndex;
        public int ToSiblingIndex;
        public LogicalElement? MoveRangeStart;
        public Node? MoveRangeEnd;
        public Comment? Marker;
    }
}
