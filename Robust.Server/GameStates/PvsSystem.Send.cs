using System;
using Prometheus;
using Robust.Shared.Log;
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
        _sendTick = _gameTiming.CurTick;

        if (_async)
        {
            _sendTask = _parallelManager.Process(_sendJob, _sendJob.Count);
            return;
        }

        using var _ = Histogram.WithLabels("Send States").NewTimer();
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick, byte[]? compressionBuffer = null) // CMU14
    {
        // CMU14: neither partial output nor a synthetic reliable ACK may escape a failed state.
        if (data.StateSerializationFailed)
            return;

        // Ensure it gets disposed if any exceptions happen.
        using var stateStream = data.StateStream;
        data.StateStream = null;

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (data.Session.Channel is not DummyChannel)
        {
            if (!data.Session.Channel.IsConnected)
                return;

            // CMU14: DebugTools.AssertNotEqual(stateStream, null);
            // No packet was serialized for a paced session.
            if (stateStream == null)
                return;
            var msg = new MsgState
            {
                StateStream = stateStream,
                // CMU14: ForceSendReliably = data.ForceSendReliably,
                // CMU14: Feedback = data.SendFeedback,
                // A separate reliable retry says nothing about the unreliable send window.
                Feedback = data.Delivery == PvsDelivery.ReliableRecovery ? null : data.SendFeedback,
                ForceSendReliably = data.Delivery != PvsDelivery.Unreliable,
                CompressionContext = ctx
            };

            // CMU14: compress once before packet allocation, then release the borrowed buffer reference.
            try
            {
                msg.CMUPrepare(compressionBuffer!);
                _netMan.ServerSendMessage(msg, data.Session.Channel);
            }
            finally
            {
                msg.CMUReleasePrepared();
            }
            // The channel can disconnect between our check and the network manager's check.
            if (msg.HasWritten && msg.ShouldSendReliably())
            {
                // CMU14: The client may receive newer states while this one is in
                // transit. Keep their base unchanged until a real ACK arrives.
                if (data.Delivery == PvsDelivery.ReliableRecovery)
                {
                    data.LastRecoveryFrom = data.FromTick;
                    return;
                }

                // Previously we pretty much always sent states reliably (due to size) which means any lost
                // fragments meant the client choked as we have already assumed the lastreceivedack works so we had to wait
                // for that one fragment to arrive.
                // CMU14: data.RequestedFull = false;
                lock (PendingAcks)
                {
                    // CMU14: publish the specific full-state tick with its synthetic ACK.
                    if (data.RequestedFull)
                        data.PendingFullReceipt = sendTick;
                    data.RequestedFull = false;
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

    private sealed class PvsSendJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => _pvs._sessions.Length;

        public void Execute(int index)
        {
            var data = _pvs._sessions[index];
            var resource = _pvs._threadResourcesPool.Get();

            try
            {
                _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick,
                    resource.GetCompressionBuffer((int) (data.StateStream?.Length ?? 0))); // CMU14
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
                _pvs._threadResourcesPool.Return(resource);
            }
        }
    }
}
