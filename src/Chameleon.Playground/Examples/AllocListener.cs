using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Chameleon.Playground.Examples;

/// <summary>Сэмплирует аллокации (GC AllocationTick, ~каждые 100 КБ) по типам. BENCH_ALLOC=1.</summary>
internal sealed class AllocListener : EventListener
{
    public readonly ConcurrentDictionary<string, long> ByType = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName is not "GCAllocationTick_V4" and not "GCAllocationTick_V3" || e.Payload is null) return;
        int i = e.PayloadNames!.IndexOf("TypeName");
        string type = i >= 0 ? e.Payload[i]?.ToString() ?? "?" : "?";
        ByType.AddOrUpdate(type, 1, (_, v) => v + 1);
    }

    public void Print()
    {
        foreach (var (t, n) in ByType.OrderByDescending(x => x.Value).Take(8))
            Console.WriteLine($"    {n,6} × ~100КБ  {t}");
        ByType.Clear();
    }
}
