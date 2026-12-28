using Robust.Shared.Configuration;

namespace Robust.Server.Configuration;

// Keep these server-only. None of the switches change the network format.
[CVarDefs]
internal static class ServerPerformanceCVars
{
    private const CVar Flags = CVar.SERVERONLY;
    public static readonly CVarDef<int> InitialStatesPerTick = CVarDef.Create("server_performance.initial_states_per_tick", 0, Flags);
    public static readonly CVarDef<bool> TransformCache = CVarDef.Create("server_performance.pvs_component_cache", false, Flags);
    public static readonly CVarDef<bool> CompactHistory = CVarDef.Create("server_performance.pvs_compact_history", false, Flags);
    public static readonly CVarDef<bool> DenseChunks = CVarDef.Create("server_performance.pvs_dense_chunks", false, Flags);
    public static readonly CVarDef<bool> BatchDeletions = CVarDef.Create("server_performance.pvs_batch_deletions", false, Flags);
    public static readonly CVarDef<bool> ViewCache = CVarDef.Create("server_performance.pvs_view_cache", false, Flags);
    public static readonly CVarDef<bool> ScheduleHeavyFirst = CVarDef.Create("server_performance.adaptive_parallelism", false, Flags);
    public static readonly CVarDef<int> ParallelThreshold = CVarDef.Create("server_performance.parallel_threshold", 2, Flags);
    public static readonly CVarDef<bool> AdaptiveCompression = CVarDef.Create("server_performance.adaptive_compression", false, Flags);
    public static readonly CVarDef<bool> SlowTickLogging = CVarDef.Create("server_performance.slow_tick_logging", false, Flags);
    public static readonly CVarDef<float> SlowTickThreshold = CVarDef.Create("server_performance.slow_tick_threshold_ms", 0f, Flags);
    public static readonly CVarDef<bool> ProfileAllocations = CVarDef.Create("server_performance.allocation_profiling", false, Flags);
    public static readonly CVarDef<bool> ExtendedMetrics = CVarDef.Create("server_performance.extended_metrics", false, Flags);
    public static readonly CVarDef<bool> WorkerMetrics = CVarDef.Create("server_performance.worker_load_metrics", false, Flags);
}
