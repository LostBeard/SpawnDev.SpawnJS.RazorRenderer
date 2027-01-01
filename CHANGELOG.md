# Changelog

All notable changes to SpawnDev.SpawnJS.RazorRenderer and SpawnDev.SpawnJS.RazorUI.

## RazorRenderer 2.2.10 - 2026-12-31

- Fixed: a literal `value=""` on an `option`, `input`, `select` or `textarea` became "True". It is empty now, as in Blazor, so choosing "none" or "automatic" in a list gives the page an empty text. Test `LiteralEmptyValueIsEmptyTest`.

## RazorRenderer 2.2.9 / RazorUI 2.2.9 - 2026-12-13 - security: ASP.NET Core 10.0.16

- Microsoft.AspNetCore.Components.Web 10.0.10 -> 10.0.16 in both packages: it brings Microsoft.Extensions.Validation
  (via Components.Forms), vulnerable below 10.0.16 (CVE-2026-136568 / GHSA-rqwp-67g9-2w53, ASP.NET Core denial of service;
  consumers saw NU1903). Reported by Lore (SpawnGen). No code change.
- RazorUI 2.2.9: on RazorRenderer 2.2.9.
- Gate: TestRunner (Release, RazorUI on the packed renderer 2.2.9) 75/0, no console errors. The runner now names the URL of
  any failed request; the test host serves the two sheets SharedStyleSheetTests attaches and no longer requests a favicon
  (they were 3 unexplained 404s in every run).

## RazorRenderer 2.2.8 / RazorUI 2.2.8 - 2026-12-12 - change fired by removing an input; mount owns its host

- RazorUI 2.2.8: on RazorRenderer 2.2.8. No change of its own.
- Gate: TestRunner (Debug, project references) 75/0 on e787f29; both new tests red-checked against 2.2.7.

- **FIX: a `change` fired by removing an input was lost** (Lore, SpawnGen Studio: Enter-to-rename). When a handler's render
  removes a focused input the user edited, the browser fires `change` on it during the removal, while it is still in the page;
  Blazor WebAssembly delivers it to `@onchange`, RazorRenderer disposed the input's listeners first. Now the node leaves the
  page before its listeners are disposed, and an event fired while a render batch is applied is dispatched right after the
  batch with the handler id it fired with. Measured with trusted key presses in Chrome against stock Blazor: same events, same
  order. Test `ChangeFiredByRemovingTheInputReachesItsHandlerTest`.
- **FIX: the mount kept the caller's host wrapper**, so a caller that disposed it after mounting (`using var host = ...`) made
  the next update that removed nodes throw a NullReferenceException (GetRootNode), leaving the renderer's tree out of step
  with the DOM. The renderer now takes its own reference. Test `MountSurvivesTheCallerDisposingItsHostTest`.

## RazorRenderer 2.2.7 / RazorUI 2.2.7 - 2026-12-11 - Blazor renderer parity; SpawnDev.SpawnJS 3.0.14

- RazorUI 2.2.7: on RazorRenderer 2.2.7 (it pinned 2.2.4). No change of its own.
- Depends on SpawnDev.SpawnJS 3.0.14 (was 3.0.13).

- **FIX: a bound `<select>` showed its first option on the first render** (Lore, SpawnGen Studio). Attributes are applied before an
  element's children are inserted, so a `<select>` received its value while it had no `<option>`s and the browser dropped it. Ported
  Blazor's deferred value (BrowserRenderer `tryApplyValueProperty` / `insertElement`): an input / select / textarea keeps the value it
  was given and takes it again once the element and its subtree are in; an `<option>` inserted or re-valued selects itself when its
  `<select>` was waiting for its value (an option added and selected in the same render). `<option value>` is an attribute; `value`
  on any other element (`<button>`, `<li>`, ...) is an attribute, as in Blazor (it was set as a property). Not ported: `<select
  multiple>` bound to an array, input value normalization (date / time). Tests `ValuePropertyTests` (5; the two `<select>` cases fail
  without the fix).
- **NEW (Blazor renderer parity, TJ: "implement other missing features while we are working on it")**, all in `ParityTests` (7, every
  one fails without its change):
  - `<select multiple>` bound to an array selects those options (also with `multiple` after `@bind`, decided from the live element
    each time, where Blazor decides once), and its change event carries the selected values as a `string[]`.
  - `time` / `datetime-local`: zero seconds dropped when the value is written (`normalizeInputValue`), added when read.
  - **FIX: a radio's change event carried `true`** (its checked state); it carries its value, as in Blazor. `checked` is a
    property on `<input>` only, an attribute elsewhere.
  - The focused element keeps focus when an update moves it (a keyed reorder took focus to `<body>`), in the document or a shadow
    root. Only updates that insert, remove or move nodes check (no interop for a text or attribute update).
  - A `<script>` inside markup runs (replaced by a new script element with its text and attributes, as Blazor does); it stays inert
    on a page that enforces Trusted Types (the refused assignment is the test: Chrome exposes `trustedTypes` everywhere).
  - Typed SpawnJS wrappers throughout (`HTMLSelectElement`, `HTMLOptionElement`, `HTMLTextAreaElement`); depends on SpawnDev.SpawnJS
    3.0.14 (those wrappers, `ShadowRoot.ActiveElement`, `Element.GetAttributeNames`). Suite 69/0.
- **PERF FIX: inserting n siblings was O(n^2)**: every insert read every existing sibling's `ParentNode` ("prune nodes removed
  out-of-band"), one JS crossing and one undisposed wrapper per sibling. First render of 100 / 400 rows: 118 / 1510 ms -> 22 / 80 ms;
  2,000 rows exhausted the heap ("Garbage collector could not allocate 155141160u bytes of memory for finalize-ready") and now take
  ~400 ms. Also no sibling walk for a single node (the common case) and the parent wrappers are disposed. A reference node removed
  out of band falls back to an append. Gate `SiblingInsertIsLinearTest` (800 vs 100 rows: 7.6x; 49x with the old pass, fails above
  20x); `ListenerCostReportTest` reports what per-element listeners cost (~33 us a row: event delegation is not worth porting).
- **FIX: mounting into an element appended after its existing content**; it replaces it, as Blazor does (Lore: a "Loading..."
  placeholder in `<div id="app">` stayed above the Studio and moved every element down 27 px). A shadow root mount is not cleared
  (it holds only the renderer's stylesheet links). Test `MountReplacesTheHostsExistingContentTest` (fails without the fix). Suite 72/0.
- **FIX: `StateHasChanged()` from a native SpawnJS event callback threw** "The current thread is not associated with the
  Dispatcher" (Lore: a canvas pointer handler, a drop handler; SpawnGen routed 50 calls through InvokeAsync). Blazor WebAssembly
  uses an inline dispatcher on the single-threaded runtime (`NullDispatcher`); the renderer now does the same when it is created
  in the browser with no SynchronizationContext (Blazor's own test), and keeps `Dispatcher.CreateDefault()` elsewhere. A throwing
  work item gives a faulted task rather than throwing into a JS callback (which would exit the runtime). Test
  `StateHasChangedFromANativeCallbackTest` (fails with Lore's error without the fix). Suite 73/0.

## 2.2.6 - 2026-12-02 - SpawnDev.SpawnJS 3.0.13

- Depends on SpawnDev.SpawnJS 3.0.13 (was 3.0.12). No code change.
- SpawnDev.SpawnJS 3.0.13: `Array<T>` is `IEnumerable<T>` (foreach / LINQ in one interop call, a snapshot); ranged
  `ToArray(start, count)` / `ToList(start, count)` are one JS `slice()` instead of one call per element.

## 2.2.5 - 2026-11-26 - SpawnDev.SpawnJS 3.0.12

- Depends on SpawnDev.SpawnJS 3.0.12 (was 3.0.10). No code change.
- SpawnDev.SpawnJS 3.0.12: `SpawnJSRuntime.AppBaseUri` works under Node (a .NET WebAssembly console app); it was
  empty there (`self` is not declared in Node, and `file:` URLs have the origin "null").

## RazorRenderer 2.2.4 / RazorUI 2.2.4 - 2026-11-16

- **RazorRenderer depends on SpawnDev.SpawnJS 3.0.10 (was 3.0.5): WebAuthn JSON converters, trimmed apps about 630 KB smaller (a narrower trim descriptor) and the 3.0.6 - 3.0.8 fixes (see SpawnDev.SpawnJS's CHANGELOG). An app that got SpawnJS only through this package stayed on 3.0.5.** RazorUI moves to RazorRenderer 2.2.4. No change of their own. RazorRendererDemo moves to SpawnDev.SpawnJS.WebWorkers 2.2.6.

## RazorRenderer 2.2.3 / RazorUI 2.2.3 - 2026-10-27

### Release
- **RazorRenderer depends on SpawnDev.SpawnJS 3.0.5** (was 3.0.2). 3.0.5 fixes `JSTape` allocating memory quadratic in
  the size of a call once its arguments outgrew one tape segment (64 KB); a big call could run the browser out of
  memory. RazorUI 2.2.3 pins RazorRenderer 2.2.3 so its consumers get it too. No change of their own. The demo moves to
  SpawnDev.SpawnJS.WebWorkers 2.2.5. Full suite 57/57.

## RazorRenderer 2.2.2 / RazorUI 2.2.2 - 2026-10-06

### Fixed
- **Clicks lost while a component re-rendered.** A DOM event's dispatch can queue behind work already waiting on the
  renderer's Dispatcher (an app's async loop leaves its continuations there). The handler id was read when the event
  fired; if the queued work re-rendered and gave the element a new handler id (any lambda capturing a loop variable or
  local does, every render, e.g. `() => Pick(item)`), the base renderer had already dropped the old id, and the event
  failed with "There is no event handler associated with this event". The id is now read when the dispatch runs, so
  the event goes to the element's current handler; an element removed meanwhile drops it quietly. Measured: 1 in 20
  clicks lost during re-renders (`QueuedEventTests`, red without the fix); found in MiniRover, where a panel's first
  click was often dropped while its page re-rendered from a 20 Hz loop.
- RazorUI 2.2.2 pins RazorRenderer 2.2.2, so RazorUI apps get the fix (no RazorUI code change).


## RazorRenderer 2.2.1 / RazorUI 2.2.1 - 2026-10-06

### Fixed
- **`@on{event}:preventDefault` and `:stopPropagation` did nothing.** Razor compiles them to attribute frames named
  `__internal_preventDefault_on{event}` / `__internal_stopPropagation_on{event}`; the renderer wrote those into the DOM
  as plain attributes, so the default action still ran and the event still bubbled. They now configure the element's
  listener, called synchronously inside the browser's dispatch: with or without a handler on the element (a flag-only
  element gets a listener that only applies it, as in Blazor), and `="cond"` turns them on and off at runtime.
- **Typed event args for every Blazor event family.** Only mouse, keyboard, change/input and focus events got their
  args type; every other event reached its handler as `EventArgs.Empty`, Blazor's cast to the typed delegate failed and
  the handler never ran - e.g. any `(PointerEventArgs e) => ...`. Now built from the same event-name table as Blazor's:
  `PointerEventArgs` (pointer*, got/lostpointercapture), `WheelEventArgs` (wheel, mousewheel), `TouchEventArgs`
  (touch*), `DragEventArgs` with its `DataTransfer` (drag*, drop), `ClipboardEventArgs` (copy, cut, paste),
  `ProgressEventArgs` (loadstart, progress, load, loadend, abort, timeout) and `ErrorEventArgs` (error; a plain
  `error` Event - a broken image - gets the ErrorEvent-only members empty). `MouseEventArgs` also carries `Detail` and
  `MovementX/Y` now.
- On SpawnDev.SpawnJS 3.0.2 (`PointerEvent.Width/Height` as double, `DataTransfer.Types`). RazorUI moves to
  RazorRenderer 2.2.1.

### Tests
- `EventFlagAndArgsTests` (13): preventDefault keeps a clicked checkbox unchecked while its handler runs and writes no
  attribute; a `="cond"` flag turned off by its handler lets the next click through; stopPropagation with a handler and
  flag-only (a bubbling button is the control); one typed handler per event family with exact values; a broken
  image's plain `error`; a DragEvent without a dataTransfer. All 11 original cases failed before the fix.
- **Gate:** suite 56/56, and 56/56 on a TRIMMED Release publish of WasmTestHost (TrimMode=full), served statically.

## RazorRenderer 2.2.0 / RazorUI 2.2.0 - 2026-10-01

- **On SpawnDev.SpawnJS 3.0.0** (was 2.1.17). RazorUI moves to RazorRenderer 2.2.0; the demo to SpawnJS.WebWorkers 2.2.1.
- **Trim and NativeAOT safe, enforced** (both packages): `IsTrimmable` + `IsAotCompatible`, IL2xxx/IL3050 are build errors.
  Component types carry `[DynamicallyAccessedMembers(All)]`, matching Blazor's own `Renderer` APIs: every
  `SpawnJSRootComponentMappingCollection.Add<TComponent>` (18), the `SpawnJSRootComponentMapping` constructors and
  `ComponentType`, and `SpawnDomRenderer.RenderComponentAsync`. `GetElement<T>` carries `PublicConstructors`.
  A caller that wraps these in its own generic method must annotate its type parameter too (the analyzer says where).
- **Gate:** suite 43/43, and 43/43 on a TRIMMED Release publish of WasmTestHost (`-p:PublishTrimmed=true`, TrimMode=full),
  served statically, `TestRunner --url`. WasmTestHost roots itself and TestsShared so no test can be trimmed out;
  the libraries were trimmed (RazorRenderer 202 -> 142 methods, RazorUI 295 -> 199).

## RazorRenderer 2.1.11 - 2026-09-16

### Added

- **`ElementRef<T>` - a typed `@ref` target.** Write `@ref="_canvas"` against an
  `ElementRef<HTMLCanvasElement>` field and ask it for the element: `using var canvas = _canvas.Get();`.
  The type says what the element IS, so nothing downstream has to name the wrapper again or get it wrong.

  🔴 **Why a holder rather than implicit operators on the wrappers.** A user-defined conversion must be
  declared in the source type or the destination type. The source is Microsoft's `ElementReference`; the
  destinations would be `HTMLCanvasElement` and friends, which live in `SpawnDev.SpawnJS` - a package that
  deliberately does not reference `Microsoft.AspNetCore.Components` and so cannot name `ElementReference`
  at all. Per-type operators would mean pushing a Blazor dependency into the dependency-free core. This
  package already references Components, so one generic type declared here covers every wrapper.

  ⭐ **It resolves lazily, and that is the point.** Converting at capture time would allocate a live JS
  slot on every capture, and `@ref` re-captures on re-render - SpawnJS slots are manual, nothing collects
  them, and the `@ref` syntax gives a component nowhere to dispose the previous value. `ElementRef<T>`
  stores only the reference (a free struct) and hands out a wrapper when asked, for the caller to
  `using`.

  ⚠️ `Get()` returns null before the first render has captured the element, and after it leaves the tree.
  Both are ordinary states.

## RazorRenderer 2.1.10 - 2026-09-16

### Fixed

- **`@ref` could not be resolved with `ElementReference.As<T>()`, and failed silently.** That extension
  ships in `SpawnDev.SpawnJS.Blazor` and resolves through `ElementReference.Context`, which it only
  recognises as Blazor's `WebElementReferenceContext`. Under `SpawnDomRenderer` it is not, so the method
  returned `null!` - a null-forgiving null from a signature that promises a value - and every caller got a
  bare `NullReferenceException` naming nothing.

  MEASURED 2026-09-16 in SpawnDev.AI: a chat transcript that would not scroll. The cause was blamed in
  turn on flex layout, on scroll-anchoring logic and on image load order, through three rounds of fixes to
  a method that had never once run, because the element lookup at the top of it silently produced nothing.

  `SpawnDomRenderer` now sets `ElementReferenceContext` to a `SpawnDomElementReferenceContext` carrying
  itself, so every `@ref` it captures knows which renderer can resolve it.

### Added

- **`ElementReference.As<T>()` / `.AsElement<T>()`** in the `SpawnDev.SpawnJS.RazorRenderer` namespace,
  resolving through that context. Identical in effect to `SpawnDomRenderer.GetElement<T>()`, which remains
  the explicit form; this is for components that do not already have the renderer to hand.

  ⚠️ **Do not reference `SpawnDev.SpawnJS.Blazor` from a `SpawnDomRenderer` app.** Two equally-applicable
  extensions with the same signature is a CS0121 ambiguity, not a silent pick. That is the correct
  outcome and costs nothing: that package exposes only this extension and
  `SpawnJSRunAsync(this WebAssemblyHost)`, neither of which a RazorRenderer app uses.

  ⚠️ It returns `T?` deliberately. A `@ref` field is not populated until after the first render, so null
  is a real answer and callers must handle it - the Blazor version's `T`-that-is-sometimes-null is exactly
  what made this expensive.

  ⭐ No global. Each reference carries its own renderer, so an element captured by one app resolves
  against that app even when two .NET WASM apps share a page - which is the scenario a static
  `Instance` would break silently.

## RazorRenderer 2.1.7 - 2026-09-13

### Fixed

- **Static SVG content rendered in the HTML namespace and drew nothing.** The Razor compiler coalesces
  every fully static element run into a single `Markup` frame, and `InsertMarkup` parsed all of them
  through an HTML `<template>`, which parses in the HTML namespace. In the common component shape -
  dynamic attributes on the `<svg>`, static geometry inside it - the `<svg>` was namespaced correctly
  while every `<polygon>`/`<circle>`/`<path>`/`<ellipse>` child became an `HTMLUnknownElement` carrying
  the right tag name and matching the right CSS, reporting zero geometry and painting nothing. Markup
  destined for an SVG subtree now parses in an `svg:g` context element so the fragment parser runs in
  foreign-content mode, matching Blazor's own `BrowserRenderer`. This is the half of the namespace fix
  that the 2.1.6 element-frame change did not cover, and it is what left `UiIcon` and consumer SVG
  (avatars) invisible after that release. Guards:
  `SvgNamespaceTests.StaticMarkupChildOfSvgIsInSvgNamespaceTest`,
  `SvgNamespaceTests.UiIconGeometryIsInSvgNamespaceTest`.
- **`<foreignObject>` itself was created in the HTML namespace.** It was excluded from the SVG namespace
  at its own creation, but `<foreignObject>` stops namespace propagation to its *content* - the element
  is an SVG element. Blazor's rule tests the parent
  (`closest.namespaceURI === SVG && closest.tagName !== 'foreignObject'`); `LogicalElement.IsSvg` now
  means "children of this node are SVG", so a `<foreignObject>` is created with `createElementNS` and
  still carries `false`. An XHTML `foreignObject` lays out and clips nothing. Guard:
  `SvgNamespaceTests.ForeignObjectReEntersHtmlNamespaceTest`.

### Added

- **MathML namespace support.** `<math>` now opens the MathML namespace exactly as `<svg>` opens SVG, on
  both paths - `createElementNS` for element frames, and a `mathml:mrow` parse context for markup frames.
  Previously every MathML element was an `HTMLUnknownElement`, which renders as unstyled inline text
  instead of maths: present, wrong, and silent. `LogicalElement.IsSvg` (bool) became
  `LogicalElement.ChildNamespace` (`ElementNamespace` - Html/Svg/MathML); both types are `internal`, so
  this is not a public API change. Branch order matches Blazor's - SVG is tested before MathML, so an
  `<svg>` nested inside a `<math>` re-opens SVG for itself and its children.
  ⚠️ MathML gets no `<foreignObject>`-style exemption, matching Blazor, whose `isMathMLElement()` tests
  only the namespace. The real MathML escape into HTML is `<annotation-xml encoding="text/html">`, which
  neither renderer implements. Guards: `MathMLNamespaceTests` (4 cases).

### Tests

- Added `SvgNamespaceTests` (5 cases) asserting `namespaceURI` across all three ways a node reaches an
  `<svg>`: element frame, markup frame, and `<foreignObject>` content. 🔴 The previous SVG assertion
  (`querySelector(".ui-icon polygon")`, labelled "SVG child namespace working") could not fail - a CSS
  type selector matches an element's **local name**, so it matched an `HTMLUnknownElement` named
  `polygon` exactly as happily as a real `SVGPolygonElement`, and passed for the entire time the defect
  was live. Suite 34 -> 39.

## RazorRenderer 1.0.7 - 2026-08-09

### Added

- **`SpawnDomRenderer.OnAfterRender(bool firstRender)` / `OnAfterRenderAsync(bool firstRender)` events.**
  Raised from `UpdateDisplayAsync` after each render batch is applied to the DOM (`firstRender` true only
  for the first batch). Mirrors `ComponentBase.OnAfterRender` at the renderer level so a background
  **service** (which is not a component) can react to rendering - e.g. do one-time work once the UI exists,
  without blocking `Ready`. Handlers run on the renderer `Dispatcher` (safe to touch component state); the
  async event is fire-and-forget with faults routed to the renderer's exception handler, so a long-running
  handler never blocks the render pipeline. Additive, binary-compatible.

### Tests

- Added `ParentChildReRenderTests` documenting/guarding standard Blazor diff behavior faithfully reproduced
  here: a parent re-render re-renders only children whose parameters changed (a parameterless/unchanged-param
  child is skipped). Verified empirically that the skip is in the base `RenderTreeDiffBuilder`, not this
  renderer.

## RazorRenderer 1.0.5 / RazorUI 1.0.2 - 2026-08-07

### Fixed

- **Markup rendering on Trusted Types-enforcing pages (YouTube, Gmail, ...).** `SpawnDomRenderer` parsed
  Blazor `Markup` frames with `DOMParser.parseFromString`, which is a Trusted Types injection sink. On a
  host page whose CSP enforces `require-trusted-types-for 'script'` the call threw
  `This document requires 'TrustedHTML'`; the exception was swallowed by `HandleException` and the render
  batch aborted mid-mutation, leaving a half-built (visibly corrupt) shadow DOM - only some elements
  rendered, re-renders removed the wrong nodes. The renderer now lazily creates a cached Trusted Type
  policy (`spawndev-razorrenderer`) and parses markup as `TrustedHTML` where the page enforces Trusted
  Types, and as a raw string everywhere else. Uses a `Callback` (not `new Function`, which such a page's
  `unsafe-eval` block also refuses) and fails loud if a restrictive `trusted-types` CSP allowlist blocks
  the policy name. Requires SpawnDev.SpawnJS 1.1.9. Guards:
  `TrustedTypesTests.MarkupRendersThroughTrustedTypesPathTest`,
  `TrustedTypesTests.TrustedTypePolicyParsesHtmlTest`.

- RazorUI 1.0.2 is a rebuild on the fixed renderer (no API change).
