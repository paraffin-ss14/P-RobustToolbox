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
        _sendJob.Width = _sessions.Length >= Math.Max(32, _parallelMgr.ParallelProcessCount * 8) ? 4 : 1;

        if (_async)
        {
            _sendTask = _parallelManager.Process(_sendJob, _sendJob.Count);
            return;
        }

        using var _ = new ServerTimer(SendTime);
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    // Each job owns exactly one payload. Serialized buffers stay immutable until
    // all jobs finish. Never share on the basis of visibility, length or a hash.
    private struct SendBatch : IDisposable
    {
        private System.IO.MemoryStream? _input;
        private ZStdPayload _payload;

        public ZStdPayload Encode(System.IO.MemoryStream input, ZStdCompressionContext ctx, int threshold)
        {
            if (_input != null && _payload.IsCompressed && input.Length > threshold &&
                input.Length == _input.Length && input.AsSpan().SequenceEqual(_input.AsSpan()))
                return _payload;

            Dispose();
            _payload = ZStdPayload.Create(input, ctx, threshold);
            _input = input;
            return _payload;
        }

        public void Dispose()
        {
            _payload.Dispose();
            _payload = default;
            _input = null;
        }
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick, ref SendBatch batch)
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
            var payload = batch.Encode(stateStream, ctx, skip ? 768 : MsgState.CompressionThreshold);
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
            if (stateStream != null)
            {
                var encoded = batch.Encode(stateStream, ctx, MsgState.CompressionThreshold);
                System.Threading.Interlocked.Add(ref ObserverBytes, encoded.EncodedSize);
                System.Threading.Interlocked.Increment(ref ObserverStates);
            }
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
        public int Width = 1;
        public int Count => (_pvs._sessions.Length + Width - 1) / Width;

        public void Execute(int index)
        {
            var end = Math.Min((index + 1) * Width, _pvs._sessions.Length);
            var batch = new SendBatch();
            // A runtime compression-level change can replace the pool while we're sending.
            var pool = _pvs._threadResourcesPool;
            var resource = pool.Get();

            try
            {
                for (var i = index * Width; i < end; i++)
                {
                    var data = _pvs._sessions[i];
                    try
                    {
                        _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick, ref batch);
                    }
                    catch (Exception e)
                    {
                        _pvs.Log.Log(LogLevel.Error, e, $"Caught exception sending state to {data.Session}.");
#if !EXCEPTION_TOLERANCE
                        throw;
#endif
                    }
                }
            }
            finally
            {
                batch.Dispose();
                pool.Return(resource);
            }
        }
    }
}
