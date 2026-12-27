using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Prometheus;
using Robust.Shared.GameObjects;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private bool _viewCacheEnabled;
    private bool _heavyFirst;
    private bool _balanceCurrent;
    private int _parallelThreshold = 2;
    private volatile bool _adaptiveCompression;
    private volatile bool _extendedMetrics;
    private bool _workerMetrics;
    private bool _profileComponents;

    private static readonly Counter ComponentBytes = Metrics.CreateCounter(
        "robust_server_component_state_allocated_bytes_total",
        "Bytes allocated on the calling thread during component state handlers.", "component");
    private static readonly ConcurrentDictionary<Type, Counter.Child> AllocationCounters = new();
    private static readonly Histogram WorkTime = Metrics.CreateHistogram(
        "robust_server_state_work_seconds", "Wall time of an individual server state operation.",
        new HistogramConfiguration { LabelNames = ["phase"], Buckets = Histogram.ExponentialBuckets(0.000001, 2, 20) });
    private static readonly Histogram.Child ComposeTime = WorkTime.WithLabels("compose");
    private static readonly Histogram.Child EncodeTime = WorkTime.WithLabels("serialize");
    private static readonly Histogram.Child CompressTime = WorkTime.WithLabels("compress");
    private static readonly Histogram.Child DispatchTime = WorkTime.WithLabels("dispatch");
    private static readonly Histogram.Child PlayerWorkTime = WorkTime.WithLabels("player");
    private static readonly Histogram.Child ReplayWorkTime = WorkTime.WithLabels("replay");
    private static readonly Histogram.Child AckWaitTime = WorkTime.WithLabels("wait_ack");
    private static readonly Counter SkippedCompression = Metrics.CreateCounter(
        "robust_server_compression_skipped_total", "Small states sent raw after an ineffective compression sample.");

    private static void RecordComponentBytes(IComponent component, long start)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        if (bytes > 0)
            AllocationCounters.GetOrAdd(component.GetType(), static type =>
                ComponentBytes.WithLabels(type.FullName ?? type.Name)).Inc(bytes);
    }

    private (long Cost, int Index)[] _work = [];
    private Action<int>? _runWorker;
    private int _nextWork;

    private bool PrepareBalancedWork()
    {
        // Uniform crowds benefit from the normal range partitions. Only reorder
        // when the busiest region has at least 50% more work than the mean.
        if (_work.Length < _sessions.Length)
            Array.Resize(ref _work, Math.Max(_sessions.Length, _work.Length * 2));
        long total = 0;
        long largest = 0;
        for (var i = 0; i < _sessions.Length; i++)
        {
            long visible = 0;
            foreach (var chunk in _sessions[i].ChunkSet)
                visible += chunk.Contents.Count;
            total += visible;
            largest = Math.Max(largest, visible);
            _work[i] = (-visible, i);
        }

        if (total == 0 || largest * _sessions.Length * 2 < total * 3)
            return false;

        // Bias towards recent cost when work was already imbalanced on the
        // previous tick. Avoid mixing elapsed timestamps with entity counts.
        if (_balanceCurrent)
        {
            for (var i = 0; i < _sessions.Length; i++)
                _work[i] = (-_sessions[i].SerializationCost, i);
        }

        return true;
    }

    private void RunBalanced(int workers)
    {
        // Keep the session array stable: send, leave and diagnostic events all
        // use its original indices. Workers claim one session at a time.
        Array.Sort(_work, 0, _sessions.Length);
        _nextWork = -2; // The first worker updates the replay, including pending writes.
        Parallel.For(0, Math.Min(workers, _sessions.Length + 1), _serializeOptions, _runWorker ??= RunWorker);
    }

    private void RunWorker(int worker)
    {
        while (true)
        {
            var next = Interlocked.Increment(ref _nextWork);
            if (next >= _sessions.Length)
                return;
            SerializeState(next < 0 ? -1 : _work[next].Index);
        }
    }

    private void FinishWork(int index, long start)
    {
        var elapsed = Stopwatch.GetTimestamp() - start;
        if (_workerMetrics)
            (index == -1 ? ReplayWorkTime : PlayerWorkTime).Observe(elapsed / (double) Stopwatch.Frequency);
        if (_balanceCurrent && index >= 0)
        {
            ref var cost = ref _sessions[index].SerializationCost;
            cost = cost == 0 ? elapsed : (cost * 3 + elapsed) / 4;
        }
    }
}
