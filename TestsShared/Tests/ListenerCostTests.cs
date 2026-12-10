using System.Diagnostics;
using SpawnDev.SpawnJS.JSObjects;
using RazorRendererTests.Components;

namespace RazorRendererTests
{
    /// <summary>
    /// A timing report, not a gate: what a per-element event listener costs a render (the renderer adds one DOM listener
    /// per element and event; Blazor delegates to one per event type). 2,000 rows with an @onclick each, against the same
    /// rows without, first render on a fresh host, alternated, median of the runs. Prints `[ListenerCost] ...`.
    /// </summary>
    public class ListenerCostTests : RendererTestBase
    {
        public ListenerCostTests(IServiceProvider services) : base(services) { }

        [RendererTest]
        public async Task ListenerCostReportTest()
        {
            HostCapabilities.RequireBrowser();
            const int rows = 2000, runs = 3;
            var r = NewRenderer(NewMappings());
            await r.Ready;
            var with = new List<double>();
            var without = new List<double>();
            for (var run = 0; run < runs + 1; run++)   // the first pair warms up and is dropped
            {
                foreach (var handlers in new[] { true, false })
                {
                    var host = NewHost();
                    var sw = Stopwatch.StartNew();
                    await r.RenderComponentAsync<ListenerCostBox>(host, new Dictionary<string, object?> { ["Count"] = rows, ["WithHandlers"] = handlers });
                    var ms = sw.Elapsed.TotalMilliseconds;
                    if (run > 0) (handlers ? with : without).Add(ms);
                    using var count = host.QuerySelectorAll(".row");
                    Assert.Equal(rows, count.Length, "rows rendered");
                }
            }
            with.Sort(); without.Sort();
            double mw = with[runs / 2], mo = without[runs / 2];
            Console.WriteLine($"[ListenerCost] {rows} rows first render, median of {runs}: with @onclick {mw:F1} ms, without {mo:F1} ms, listeners {mw - mo:F1} ms ({(mw - mo) / rows * 1000:F1} us a row)");
        }

        /// <summary>
        /// GATE: inserting n siblings is linear. Every insert used to read every existing sibling's ParentNode (O(n^2)
        /// crossings and undisposed wrappers): 100 / 400 rows took 118 / 1510 ms and 2,000 rows exhausted the heap. A
        /// machine-independent ratio: 800 rows against 100 is ~8x when linear, ~64x when quadratic; fails above 20x.
        /// </summary>
        [RendererTest]
        public async Task SiblingInsertIsLinearTest()
        {
            HostCapabilities.RequireBrowser();
            var r = NewRenderer(NewMappings());
            await r.Ready;
            async Task<double> RenderMs(int rows)
            {
                var times = new List<double>();
                for (var run = 0; run < 4; run++)   // the first run warms up and is dropped
                {
                    var host = NewHost();
                    var sw = Stopwatch.StartNew();
                    await r.RenderComponentAsync<ListenerCostBox>(host, new Dictionary<string, object?> { ["Count"] = rows, ["WithHandlers"] = false });
                    if (run > 0) times.Add(sw.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                return times[1];
            }
            var small = await RenderMs(100);
            var large = await RenderMs(800);
            var ratio = large / Math.Max(small, 0.001);
            Console.WriteLine($"[SiblingInsert] 100 rows {small:F1} ms, 800 rows {large:F1} ms, ratio {ratio:F1} (linear ~8, quadratic ~64)");
            Assert.True(ratio < 20, $"rendering 800 siblings took {ratio:F1}x the time of 100 (100: {small:F1} ms, 800: {large:F1} ms): sibling insert is no longer linear");
        }
    }
}
