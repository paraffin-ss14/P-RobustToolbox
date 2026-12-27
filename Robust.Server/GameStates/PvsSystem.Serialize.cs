using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Threading.Tasks;
using Robust.Server.DataMetrics;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    [Dependency] private IRobustSerializer _serializer = default!;
    private readonly ParallelOptions _serializeOptions = new();
    private Action<int>? _serializeSession;
    private volatile int _initialStateCapacity;

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = new ServerTimer(SerializeTime);
        _oldestAck = GameTick.MaxValue.Value;
        _cacheTransforms = _transformCacheEnabled && CullingEnabled && _sessions.Length >= 4;
        if (_cacheTransforms)
            _transforms ??= new TransformEntry?[CacheSize];
        try
        {
            RunSerialization();
        }
        finally
        {
            if (_cacheTransforms)
            {
                Array.Clear(_transforms!);
                _cacheTransforms = false;
            }
        }
    }

    private void RunSerialization()
    {
        var workers = _parallelMgr.ParallelProcessCount;
        _balanceCurrent = _heavyFirst && CullingEnabled && workers > 1 && _sessions.Length > workers &&
                          _sessions.Length >= _parallelThreshold && PrepareBalancedWork();
        // Even an idle server must drain pending replay writes. Avoid setting up
        // a parallel loop when there is no useful work to overlap.
        if (_sessions.Length == 0 || workers == 1 || (_sessions.Length < _parallelThreshold && !_replay.IsRecording))
        {
            for (var i = -1; i < _sessions.Length; i++)
                SerializeState(i);
            return;
        }

        _serializeOptions.MaxDegreeOfParallelism = workers;
        if (_balanceCurrent)
        {
            RunBalanced(workers);
            return;
        }

        Parallel.For(-1, _sessions.Length, _serializeOptions, _serializeSession ??= SerializeState);
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        var start = _balanceCurrent || _workerMetrics ? Stopwatch.GetTimestamp() : 0;
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i]);
            else
                _replay.Update();

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }
        finally
        {
            if (start != 0)
                FinishWork(i, start);
        }
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data)
    {
        try
        {
            var start = _extendedMetrics ? Stopwatch.GetTimestamp() : 0;
            var state = ComputeSessionState(data);
            if (start != 0)
                ComposeTime.Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
            InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);
            DebugTools.AssertEqual(data.StateStream, null);

            // Only publish complete states to the send job.
            if (data.Session.Channel is not DummyChannel || Observers.Count > 0)
            {
                var buffer = data.GetStateBuffer();
                // When many players join together, the first few serializations
                // give a size hint. Do not copy or reuse another player's bytes.
                var initial = data.FromTick == GameTick.Zero && _sessions.Length >= 8;
                if (initial && buffer.Capacity == 0)
                    buffer.Capacity = _initialStateCapacity;
                if (start != 0)
                    start = Stopwatch.GetTimestamp();
                _serializer.SerializeDirect(buffer, state);
                if (initial)
                    _initialStateCapacity = (int)Math.Min(2 * 1024 * 1024, buffer.Length + buffer.Length / 8);
                if (start != 0)
                    EncodeTime.Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
                data.StateStream = buffer;
            }
        }
        finally
        {
            ClearSessionState(data);
        }
    }
}
