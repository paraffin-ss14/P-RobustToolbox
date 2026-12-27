using System;
using System.Threading;
using Robust.Server.DataMetrics;
using Robust.Shared.Enums;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling entities leaving a player's pvs range.
internal sealed partial class PvsSystem
{
    private WaitHandle? _leaveTask;

    private void ProcessLeavePvs()
    {
        if (!CullingEnabled || _sessions.Length == 0)
            return;

        DebugTools.AssertNull(_leaveTask);

        if (_async)
        {
            _leaveTask = _parallelMgr.Process(_leaveJob, _leaveJob.Count);
            return;
        }

        using var _ = new ServerTimer(LeaveTime);
        _parallelMgr.ProcessNow(_leaveJob, _leaveJob.Count);
    }

    /// <summary>
    /// Figure out what entities are no longer visible to the client. These entities are sent reliably to the client
    /// in a separate net message. This has to be called after EntityData.LastSent is updated.
    /// </summary>
    private void ProcessLeavePvs(PvsSession session)
    {
        if (session.DisableCulling || session.Session.Status != SessionStatus.InGame)
            return;

        if (session.LastSent == null)
            return;

        var (toTick, lastSent) = session.LastSent.Value;

        // An identical or longer prefix proves that no entity left the view.
        if (session.PreviouslySent.TryGetValue(toTick, out var current) && lastSent.IsPrefixOf(current))
            return;

        var entries = session.DataMemory.GetSpan();
        foreach (var intPtr in lastSent.Indices)
        {
            ref var data = ref entries[intPtr.Index];
            if (data.LastSeen == toTick)
                continue;

            ref var meta = ref _metadataMemory.GetRef(intPtr.Index);
            if (meta.IsChunkEntity)
                session.LeftViewChunkEntities.Add(IndexToNetEntity(intPtr));
            else
                session.LeftView.Add(IndexToNetEntity(intPtr));

            data.LastLeftView = toTick;
        }

        if (session.LeftView.Count == 0 && session.LeftViewChunkEntities.Count == 0)
            return;

        var pvsMessage = new MsgStateLeavePvs
        {
            Entities = session.LeftView,
            ChunkEntities = session.LeftViewChunkEntities,
            Tick = toTick,
        };

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        try
        {
            if (session.Session.Status == SessionStatus.InGame && session.Channel is not (null or DummyChannel))
                _netMan.ServerSendMessage(pvsMessage, session.Channel);
        }
        finally
        {
            session.LeftView.Clear();
            session.LeftViewChunkEntities.Clear();
        }
    }

    private record struct PvsLeaveJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 2;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._sessions.Length;


        public void Execute(int index)
        {
            try
            {
                _pvs.ProcessLeavePvs(_pvs._sessions[index]);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing pvs-leave messages.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
        }
    }
}
