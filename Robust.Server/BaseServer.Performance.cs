using System;
using System.Diagnostics;
using Prometheus;
using Robust.Server.Configuration;

namespace Robust.Server;

internal sealed partial class BaseServer
{
    private bool _logSlowTicks;
    private bool _measureTickMemory;
    private double _slowTickMs;
    private long _lastSlowLog;
    private int _suppressedSlowTicks;

    private static readonly Counter TickAllocations = Metrics.CreateCounter(
        "robust_server_tick_allocated_bytes_total", "Approximate process-wide managed allocations during server updates.");
    private static readonly Counter TickGcPauses = Metrics.CreateCounter(
        "robust_server_tick_gc_pause_seconds_total", "Change in cumulative GC pause duration during server updates.");

    private void ConfigureTickDiagnostics()
    {
        _config.OnValueChanged(ServerPerformanceCVars.SlowTickLogging, value => _logSlowTicks = value, true);
        _config.OnValueChanged(ServerPerformanceCVars.SlowTickThreshold,
            value => _slowTickMs = float.IsFinite(value) && value > 0 ? value : 0, true);
        _config.OnValueChanged(ServerPerformanceCVars.ProfileAllocations, value => _measureTickMemory = value, true);
    }

    private void ObserveTick(long start, long beforeSystems, long afterSystems, long beforeState,
        long end, long allocated, TimeSpan paused)
    {
        var bytes = Math.Max(0, GC.GetTotalAllocatedBytes() - allocated);
        var gc = GC.GetTotalPauseDuration() - paused;
        if (_measureTickMemory)
        {
            TickAllocations.Inc(bytes);
            TickGcPauses.Inc(gc.TotalSeconds);
        }

        var elapsed = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
        if (!_logSlowTicks || elapsed <= (_slowTickMs > 0 ? _slowTickMs : _time.TickPeriod.TotalMilliseconds))
            return;

        var trace = FormattableString.Invariant($"tick={_time.CurTick} elapsedMs={elapsed:F2} preMs={Stopwatch.GetElapsedTime(start,beforeSystems).TotalMilliseconds:F2} systemsMs={Stopwatch.GetElapsedTime(beforeSystems,afterSystems).TotalMilliseconds:F2} postMs={Stopwatch.GetElapsedTime(afterSystems,beforeState).TotalMilliseconds:F2} stateMs={Stopwatch.GetElapsedTime(beforeState,end).TotalMilliseconds:F2} bytes={bytes} gcMs={gc.TotalMilliseconds:F2} players={_playerManager.PlayerCount} entities={_entityManager.EntityCount}");
        var gcDetail = "";
        if (gc.TotalMilliseconds >= 10)
        {
            // The latest completed GC may cover more than this individual tick.
            var last = GC.GetGCMemoryInfo();
            gcDetail = FormattableString.Invariant($" lastGc={last.Index} generation={last.Generation} compacted={last.Compacted} concurrent={last.Concurrent} heapBytes={last.HeapSizeBytes} fragmentedBytes={last.FragmentedBytes} promotedBytes={last.PromotedBytes} pinned={last.PinnedObjectsCount}");
        }
        SlowTicks.Record(trace + gcDetail);
        if (_lastSlowLog != 0 && Stopwatch.GetElapsedTime(_lastSlowLog, end).TotalSeconds < 5)
        {
            _suppressedSlowTicks++;
            return;
        }

        _lastSlowLog = end;
        _logger.Warning($"Slow tick {_time.CurTick} elapsed={elapsed:F2}ms budget={_time.TickPeriod.TotalMilliseconds:F2}ms " +
                        $"players={_playerManager.PlayerCount} entities={_entityManager.EntityCount} " +
                        $"pre={Stopwatch.GetElapsedTime(start, beforeSystems).TotalMilliseconds:F2}ms " +
                        $"systems={Stopwatch.GetElapsedTime(beforeSystems, afterSystems).TotalMilliseconds:F2}ms " +
                        $"post={Stopwatch.GetElapsedTime(afterSystems, beforeState).TotalMilliseconds:F2}ms " +
                        $"state={Stopwatch.GetElapsedTime(beforeState, end).TotalMilliseconds:F2}ms " +
                        $"processBytes={bytes} gcPause={gc.TotalMilliseconds:F2}ms suppressed={_suppressedSlowTicks}{gcDetail}");
        _suppressedSlowTicks = 0;
    }
}
