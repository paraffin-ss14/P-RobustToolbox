using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using Robust.Server.DataMetrics;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    /// <summary>
    /// Compress and send game states to connected clients.
    /// </summary>
    private void SendStates()
    {
        DebugTools.AssertNull(_sendTask);
        if (_sessions.Length == 0)
            return;

        _sendTick = _gameTiming.CurTick;

        if (_async)
        {
            _sendTask = _parallelManager.Process(_sendJob, _sendJob.Count);
            return;
        }

        using var _ = new ServerTimer(SendTime);
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick)
    {
        var stateStream = data.StateStream;
        data.StateStream = null;

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (data.Session.Channel is not DummyChannel)
        {
            if (stateStream == null || !data.Session.Channel.IsConnected)
                return;

            var start = _extendedMetrics ? Stopwatch.GetTimestamp() : 0;
            var sample = _adaptiveCompression && stateStream.Length is > MsgState.CompressionThreshold and <= 768;
            var skip = sample && data.SmallPacketCooldown > 0;
            using var payload = ZStdPayload.Create(stateStream, ctx, skip ? 768 : MsgState.CompressionThreshold);
            if (start != 0)
                CompressTime.Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);

            if (skip)
            {
                data.SmallPacketCooldown--;
                if (_measurePayloads)
                    SkippedCompression.Inc();
            }
            else if (sample && payload.CompressedLength * 100 >= payload.UncompressedLength * 95)
            {
                // Retry after eight small updates. Large states always use the configured Zstd level.
                data.SmallPacketCooldown = 8;
            }
            var msg = new MsgState
            {
                Payload = payload,
                ForceSendReliably = data.ForceSendReliably
            };

            if (start != 0)
                start = Stopwatch.GetTimestamp();
            _netMan.ServerSendMessage(msg, data.Session.Channel);
            if (start != 0)
                DispatchTime.Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
            // The channel can disconnect between our check and the network manager's check.
            if (!msg.HasWritten)
                return;

            if (_measurePayloads)
            {
                StateBytes.Inc(payload.UncompressedLength);
                PayloadBytes.Inc(payload.EncodedSize);
            }

            if (msg.ShouldSendReliably())
            {
                // Previously we pretty much always sent states reliably (due to size) which means any lost
                // fragments meant the client choked as we have already assumed the lastreceivedack works so we had to wait
                // for that one fragment to arrive.
                data.RequestedFull = false;
                lock (PendingAcks)
                {
                    data.LastReceivedAck = sendTick;
                    PendingAcks.Add(data.Session);
                }
            }
        }
        else
        {
            // Always "ack" dummy sessions.
            data.RequestedFull = false;
            lock (PendingAcks)
            {
                data.LastReceivedAck = sendTick;
                PendingAcks.Add(data.Session);
            }
        }
    }

    private record struct PvsSendJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._sessions.Length;

        public void Execute(int index)
        {
            var data = _pvs._sessions[index];
            // A runtime compression-level change can replace the pool while we're sending.
            var pool = _pvs._threadResourcesPool;
            var resource = pool.Get();

            try
            {
                _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while sending mail for {data.Session}.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
            finally
            {
                pool.Return(resource);
            }
        }
    }
}
