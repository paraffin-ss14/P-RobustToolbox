using System.Diagnostics;
using Prometheus;

namespace Robust.Server.DataMetrics;

/// <summary>Measures an already-bound phase in seconds without allocating a timer per tick.</summary>
internal readonly ref struct ServerTimer(Histogram.Child phase)
{
    private readonly long _start = Stopwatch.GetTimestamp();

    public void Dispose()
    {
        phase.Observe(Stopwatch.GetElapsedTime(_start).TotalSeconds);
    }
}
