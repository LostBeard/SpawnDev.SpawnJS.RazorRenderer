using SpawnDev.SpawnJS.JSObjects;
using RazorRendererTests.Components;

namespace RazorRendererTests
{
    /// <summary>
    /// Behaviour ported from Blazor's own renderer (BrowserRenderer + its change event args, .NET 10), TJ 2026-12-10:
    /// "If you see other missing features or issues in RazorRenderer ... we should implement them".
    /// </summary>
    public class ParityTests : RendererTestBase
    {
        public ParityTests(IServiceProvider services) : base(services) { }

        async Task<Element> RenderAsync()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var mappings = NewMappings();
            mappings.Add<ParityBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            return host;
        }

        static string SelectedValues(Element host, string selector)
        {
            using var select = host.QuerySelector<HTMLSelectElement>(selector);
            Assert.NotNull(select, $"{selector} not found");
            using var selected = select!.SelectedOptions;
            var values = new List<string>();
            for (var i = 0; i < selected.Length; i++)
            {
                using var o = selected.Item<HTMLOptionElement>(i);
                values.Add(o?.Value ?? "");
            }
            return string.Join(",", values);
        }

        string InputValue(Element host, string selector)
        {
            using var input = host.QuerySelector<HTMLInputElement>(selector);
            Assert.NotNull(input, $"{selector} not found");
            return input!.Value ?? "";
        }

        /// <summary>A &lt;select multiple&gt; bound to a string[] selects those options on the first render.</summary>
        [RendererTest]
        public async Task MultiSelectBindSelectsTheArrayTest()
        {
            var host = await RenderAsync();
            Assert.Equal("b,c", SelectedValues(host, "[data-multi]"), "a <select multiple> bound to [b, c] must select b and c");
        }

        /// <summary>A literal value="" is empty on every element, not "True" (Worf, BrainSpawn, 2026-12-29: "automatic" in a list gave the page "True").</summary>
        [RendererTest]
        public async Task LiteralEmptyValueIsEmptyTest()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var mappings = NewMappings();
            mappings.Add<EmptyValueBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            Assert.Equal("cuda", SelectedValues(host, "[data-choice]"), "the bound choice");
            using (var option = host.QuerySelector<HTMLOptionElement>("[data-choice] option"))
                Assert.Equal("", option!.GetAttribute("value"), "the value of <option value=\"\">");
            Assert.Equal("", SelectedValues(host, "[data-literal]"), "<select value=\"\"> has to select the option with the empty value");
            using (var select = host.QuerySelector<HTMLSelectElement>("[data-literal]"))
                Assert.Equal(1, select!.SelectedIndex, "the selected option of <select value=\"\">");
            Assert.Equal("", InputValue(host, "[data-input]"), "<input value=\"\">");
            Assert.Equal("", InputValue(host, "[data-flag]"), "<input value=\"@true\">, as in Blazor");
            using (var area = host.QuerySelector<HTMLTextAreaElement>("[data-area]"))
                Assert.Equal("", area!.Value, "<textarea value=\"\">");
            using (var button = host.QuerySelector<Element>("[data-button]"))
                Assert.Equal("", button!.GetAttribute("value"), "<button value=\"\">");

            using (var select = host.QuerySelector<HTMLSelectElement>("[data-choice]"))
            {
                select!.SelectedIndex = 0;
                using var ev = new Event("change");
                select.DispatchEvent(ev);
            }
            using var chosen = host.QuerySelector<Element>("[data-chosen]");
            Assert.Equal("[]", chosen!.TextContent, "choosing the option with the empty value");
        }

        /// <summary>The same with `multiple` after @bind in the markup and the options from a loop.</summary>
        [RendererTest]
        public async Task MultiSelectWithMultipleAfterBindTest()
        {
            var host = await RenderAsync();
            Assert.Equal("x,z", SelectedValues(host, "[data-multi-late]"), "`multiple` written after @bind must still select x and z");
        }

        /// <summary>Choosing options in a &lt;select multiple&gt; reads back as the array of selected values.</summary>
        [RendererTest]
        public async Task MultiSelectReadsBackAnArrayTest()
        {
            var host = await RenderAsync();
            using (var select = host.QuerySelector<HTMLSelectElement>("[data-multi]"))
            {
                for (var i = 0; i < select!.Length; i++)
                {
                    using var o = select.Item(i);
                    o!.Selected = o.Value is "a" or "d";
                }
                using var ev = new Event("change");
                select.DispatchEvent(ev);
            }
            var ok = await WaitForAsync(() => TextOf(host, "[data-multi-echo]") == "a,d");
            Assert.True(ok, $"@bind on a <select multiple> did not read back [a, d] (echo '{TextOf(host, "[data-multi-echo]")}')");
        }

        /// <summary>time / datetime-local: zero seconds dropped on write, added on read (Blazor's formats).</summary>
        [RendererTest]
        public async Task TimeAndDateTimeLocalFormatsTest()
        {
            var host = await RenderAsync();
            Assert.Equal("13:45", InputValue(host, "[data-time]"), "a bound time input shows HH:mm when the seconds are zero");
            Assert.Equal("2026-12-10T09:30", InputValue(host, "[data-dtl]"), "a bound datetime-local input shows minutes when the seconds are zero");

            using (var input = host.QuerySelector<HTMLInputElement>("[data-time]"))
            {
                input!.Value = "14:30";
                using var ev = new Event("change");
                input.DispatchEvent(ev);
            }
            using (var input = host.QuerySelector<HTMLInputElement>("[data-dtl]"))
            {
                input!.Value = "2027-01-02T03:04";
                using var ev = new Event("change");
                input.DispatchEvent(ev);
            }
            var ok = await WaitForAsync(() => TextOf(host, "[data-time-echo]") == "14:30:00" && TextOf(host, "[data-dtl-echo]") == "2027-01-02T03:04:00");
            Assert.True(ok, $"time / datetime-local did not read back (echo '{TextOf(host, "[data-time-echo]")}', '{TextOf(host, "[data-dtl-echo]")}')");
        }

        /// <summary>A radio's change event carries its value (it used to carry its checked state, true).</summary>
        [RendererTest]
        public async Task RadioChangeCarriesItsValueTest()
        {
            var host = await RenderAsync();
            using (var radio = host.QuerySelector<HTMLInputElement>("[data-radio]"))
                radio!.Click();
            var ok = await WaitForAsync(() => TextOf(host, "[data-radio-echo]") == "x");
            Assert.True(ok, $"a radio's change value must be its value 'x' (echo '{TextOf(host, "[data-radio-echo]")}')");
        }

        /// <summary>The focused input keeps focus when a keyed reorder moves it in the DOM.</summary>
        [RendererTest]
        public async Task FocusKeptThroughKeyedReorderTest()
        {
            var host = await RenderAsync();
            using (var a = host.QuerySelector<HTMLInputElement>("[data-row='A']"))
            {
                a!.Focus();
                using var ev = new Event("input");
                a.DispatchEvent(ev);
            }
            var ok = await WaitForAsync(() =>
            {
                using var last = host.QuerySelector<HTMLElement>("[data-rows] > :last-child");
                return last?.GetAttribute("data-row") == "A";
            });
            Assert.True(ok, "the keyed rows did not reorder");
            using var active = Document.ActiveElement;
            Assert.True(active?.GetAttribute("data-row") == "A", $"focus left the reordered input (active: '{active?.TagName}' data-row '{active?.GetAttribute("data-row")}')");
        }

        /// <summary>
        /// Mounting into an element replaces what it held (Blazor), e.g. a "Loading..." placeholder in &lt;div id="app"&gt;
        /// (Lore: it stayed above the Studio and moved every element down 27 px).
        /// </summary>
        [RendererTest]
        public async Task MountReplacesTheHostsExistingContentTest()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            using (var placeholder = Document.CreateElement<HTMLDivElement>("div"))
            {
                placeholder.ClassName = "boot";
                placeholder.TextContent = "Loading...";
                host.Append(placeholder);
            }
            var mappings = NewMappings();
            mappings.Add<ParityBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            using var stale = host.QuerySelector<HTMLElement>(".boot");
            Assert.True(stale is null, "the host's placeholder is still there after the first render");
            using var app = host.QuerySelector<HTMLElement>("[data-parity]");
            Assert.NotNull(app, "the component did not render into the host");
        }

        /// <summary>
        /// StateHasChanged() from a native SpawnJS event callback re-renders, as under Blazor WebAssembly (single-threaded:
        /// an inline dispatcher). It threw "The current thread is not associated with the Dispatcher" (Lore).
        /// </summary>
        [RendererTest]
        public async Task StateHasChangedFromANativeCallbackTest()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var mappings = NewMappings();
            mappings.Add<NativeCallbackBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            var ok = await WaitForAsync(() => TextOf(host, "[data-native-count]") == "0");
            Assert.True(ok, "NativeCallbackBox did not render");
            using (var target = host.QuerySelector<HTMLElement>("[data-native]"))
            {
                await Task.Delay(50);   // OnAfterRender registered the native listener
                using var ev = new Event("native-ping");
                target!.DispatchEvent(ev);
                target.DispatchEvent(ev);
            }
            ok = await WaitForAsync(() => TextOf(host, "[data-native-count]") == "2");
            Assert.True(ok, $"StateHasChanged() from a native callback did not re-render (count '{TextOf(host, "[data-native-count]")}')");
        }

        // Focus the input, edit it the way typing does (execCommand insertText marks the value user-edited, so removing the
        // focused input fires `change`), then press Enter (its handler removes the input).
        async Task EditThenEnterAsync(Element host)
        {
            using var input = host.QuerySelector<HTMLInputElement>("[data-cor-input]");
            Assert.NotNull(input, "ChangeOnRemoveBox did not render its input");
            input!.Focus();
            input.SetSelectionRange(1, 1);
            Document.JSRef!.CallVoid("execCommand", "insertText", false, "x");
            using var enter = new KeyboardEvent("keydown", new KeyboardEventOptions { Key = "Enter", Bubbles = true });
            input.DispatchEvent(enter);
            await Task.CompletedTask;
        }

        /// <summary>
        /// The `change` the browser fires while removing a focused, edited input (its own Enter handler removed it) reaches
        /// @onchange, as under Blazor WebAssembly. RazorRenderer 2.2.7 disposed the input's listeners before removing it,
        /// so SpawnGen's Enter-to-rename lost the new name (measured with trusted key presses in Chrome, 2026-12-11).
        /// </summary>
        [RendererTest]
        public async Task ChangeFiredByRemovingTheInputReachesItsHandlerTest()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var mappings = NewMappings();
            mappings.Add<ChangeOnRemoveBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            Assert.True(await WaitForAsync(() => TextOf(host, "[data-cor-shown]") == "shown"), "ChangeOnRemoveBox did not render");
            await EditThenEnterAsync(host);
            Assert.True(await WaitForAsync(() => TextOf(host, "[data-cor-shown]") == "removed"), "Enter did not remove the input");
            var ok = await WaitForAsync(() => TextOf(host, "[data-cor-changed]") == "ax");
            Assert.True(ok, $"the change fired while the input was removed did not reach @onchange (got '{TextOf(host, "[data-cor-changed]")}', want 'ax')");
        }

        /// <summary>
        /// A caller may dispose its host wrapper after mounting (`using var host = ...`): the renderer keeps its own
        /// reference. 2.2.7 kept the caller's wrapper, and the next update that removed nodes threw a
        /// NullReferenceException in GetRootNode, leaving the renderer's tree out of step with the DOM.
        /// </summary>
        [RendererTest]
        public async Task MountSurvivesTheCallerDisposingItsHostTest()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var r = NewRenderer(NewMappings());
            await r.Ready;
            using (var callersWrapper = host.JSRefAs<Element>())
                await r.RenderComponentAsync<ChangeOnRemoveBox>(callersWrapper);
            Assert.True(await WaitForAsync(() => TextOf(host, "[data-cor-shown]") == "shown"), "ChangeOnRemoveBox did not render");
            await EditThenEnterAsync(host);
            var ok = await WaitForAsync(() => TextOf(host, "[data-cor-shown]") == "removed" && TextOf(host, "[data-cor-changed]") == "ax");
            Assert.True(ok, $"after the caller disposed its host wrapper the update failed (shown '{TextOf(host, "[data-cor-shown]")}', changed '{TextOf(host, "[data-cor-changed]")}')");
        }

        /// <summary>A &lt;script&gt; inside markup runs once, with its attributes.</summary>
        [RendererTest]
        public async Task ScriptInMarkupRunsTest()
        {
            JS.Set("__rrMarkupScriptRuns", 0);
            var host = await RenderAsync();
            Assert.Equal(1, JS.Get<int>("__rrMarkupScriptRuns"), "a <script> in markup must run exactly once");
            using var script = host.QuerySelector<HTMLScriptElement>("script[data-from-markup='yes']");
            Assert.NotNull(script, "the markup <script> lost its attributes");
        }
    }
}
