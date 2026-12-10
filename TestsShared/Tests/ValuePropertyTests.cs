using SpawnDev.SpawnJS.JSObjects;
using RazorRendererTests.Components;

namespace RazorRendererTests
{
    /// <summary>
    /// The DOM <c>value</c> cases Blazor's renderer treats specially (BrowserRenderer.tryApplyValueProperty /
    /// insertElement). Lore (SpawnGen Studio, 2026-12-10): a bound <c>&lt;select&gt;</c> showed its first option on the
    /// first render, because its value was applied before its options existed and the browser drops a value no option
    /// matches.
    /// </summary>
    public class ValuePropertyTests : RendererTestBase
    {
        public ValuePropertyTests(IServiceProvider services) : base(services) { }

        string ValueOf(Element host, string selector)
        {
            using var el = host.QuerySelector<HTMLInputElement>(selector);
            Assert.NotNull(el, $"{selector} not found");
            return el!.Value ?? "";
        }

        async Task<Element> RenderBoxAsync()
        {
            HostCapabilities.RequireBrowser();
            var host = NewHost();
            var mappings = NewMappings();
            mappings.Add<SelectBindBox>(host);
            var r = NewRenderer(mappings);
            await r.Ready;
            return host;
        }

        /// <summary>The first render shows the bound option, not the first one.</summary>
        [RendererTest]
        public async Task SelectBindShowsBoundValueOnFirstRenderTest()
        {
            var host = await RenderBoxAsync();
            Assert.Equal("c", ValueOf(host, "[data-select]"), "a bound <select> must show its bound value after the first render");
        }

        /// <summary>An option added and selected in the same render ends up selected.</summary>
        [RendererTest]
        public async Task SelectBindOptionAddedAndSelectedInOneRenderTest()
        {
            var host = await RenderBoxAsync();
            using (var add = host.QuerySelector<HTMLElement>("[data-add]"))
                add!.Click();
            var ok = await WaitForAsync(() => TextOf(host, "[data-echo]") == "d");
            Assert.True(ok, $"the click did not re-render (echo '{TextOf(host, "[data-echo]")}')");
            Assert.Equal("d", ValueOf(host, "[data-select]"), "the option added in the same render as the select's new value must be selected");
        }

        /// <summary>Choosing an option reads back through @bind.</summary>
        [RendererTest]
        public async Task SelectBindReadsBackTheChosenOptionTest()
        {
            var host = await RenderBoxAsync();
            using (var select = host.QuerySelector<HTMLInputElement>("[data-select]"))
            {
                select!.Value = "b";
                using var ev = new Event("change");
                select.DispatchEvent(ev);
            }
            var ok = await WaitForAsync(() => TextOf(host, "[data-echo]") == "b");
            Assert.True(ok, $"@bind on a <select> did not read back the chosen option (echo '{TextOf(host, "[data-echo]")}')");
        }

        /// <summary>A bound textarea shows its value.</summary>
        [RendererTest]
        public async Task TextareaBindShowsBoundValueTest()
        {
            var host = await RenderBoxAsync();
            Assert.Equal("hello area", ValueOf(host, "[data-area]"), "a bound <textarea> must show its value");
        }

        /// <summary>A range input's value is applied after its own min/max, so it is not clamped to the default max (100).</summary>
        [RendererTest]
        public async Task RangeInputValueAppliedAfterMinMaxTest()
        {
            var host = await RenderBoxAsync();
            Assert.Equal("750", ValueOf(host, "[data-range]"), "a range input's bound value was clamped: it was applied before its max attribute");
        }
    }
}
