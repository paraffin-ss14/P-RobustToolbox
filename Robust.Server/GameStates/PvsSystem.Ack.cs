using System;
using System.Threading;
using Robust.Server.DataMetrics;
using Robust.Shared.Enums;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code relating to acknowledging game states received by clients.
internal sealed partial class PvsSystem
{
    /// <summary>
    ///     Invoked when a client ack message is received. Queues up for processing in parallel prior to sending game
    ///     state data.
    /// </summary>
    internal void OnClientAck(ICommonSession session, GameTick ackedTick)
    {
        DebugTools.Assert(ackedTick < _gameTiming.CurTick);
        if (!PlayerData.TryGetValue(session, out var sessionData))
            return;

        lock (PendingAcks)
        {
            if (ackedTick <= sessionData.LastReceivedAck)
                return;

            sessionData.LastReceivedAck = ackedTick;
            PendingAcks.Add(session);
        }
    }

    /// <summary>
    ///     Processes queued client acks in parallel
    /// </summary>
    private WaitHandle? ProcessQueuedAcks()
    {
        // ProcessDisconnections has already waited for the send job and this runs on the game thread too sooo.
        // ReSharper disable InconsistentlySynchronizedField
        if (PendingAcks.Count == 0)
            return null;

        foreach (var session in PendingAcks)
        {
            if (session.Status != SessionStatus.Disconnected)
                _toAck.Add(GetOrNewPvsSession(session));
        }

        PendingAcks.Clear();
        // ReSharper restore InconsistentlySynchronizedField

        if (_toAck.Count == 0)
            return null;

        if (!_async)
        {
            using var _ = new ServerTimer(AckTime);
            _parallelManager.ProcessNow(_ackJob, _ackJob.Count);
            return null;
        }

        return _parallelManager.Process(_ackJob, _ackJob.Count);
    }

    private record struct PvsAckJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._toAck.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.ProcessQueuedAck(_pvs._toAck[index]);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing PVS acks.");
            }
        }
    }

    private record struct PvsChunkJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._dirtyChunks.Count;

        public void Execute(int index)
        {
            try
            {
                _pvs.UpdateDirtyChunks(index);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while updating dirty PVS chunks.");
            }
        }
    }

    /// <summary>
    ///     Process a given client's queued ack.
    /// </summary>
    private void ProcessQueuedAck(PvsSession session)
    {
        var ackedTick = session.LastReceivedAck;
        PvsHistory ackedEnts;
        var release = false;

        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;
            ackedEnts = overflowEnts;
            release = true;

            // Even though the acked tick might be newer, we have no guarantee that the client received the cached tick,
            // so discard it unless they happen to be equal.
            if (overflowTick != ackedTick)
            {
                overflowEnts.Release(_entDataListPool);
                return;
            }
        }
        else if (!session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
            return;

        try
        {
            var dataMemory = session.DataMemory.GetSpan();
            foreach (var index in ackedEnts.Indices)
            {
                ref var data = ref dataMemory[index.Index];
                DebugTools.AssertNotEqual(data.LastSeen, GameTick.Zero);
                DebugTools.Assert(data.LastSeen >= ackedTick);
                data.EntityLastAcked = ackedTick;
            }
        }
        finally
        {
            if (release)
                ackedEnts.Release(_entDataListPool);
        }

        // The client acked a tick. If they requested a full state, this ack happened some time after that, so we can safely set this to false
        session.RequestedFull = false;
    }
}
