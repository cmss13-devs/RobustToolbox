using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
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
    private void OnClientAck(ICommonSession session, GameTick ackedTick)
    {
        // CMU14: Validate the tick before changing either baseline.
        // DebugTools.Assert(ackedTick < _gameTiming.CurTick);
        if (!PlayerData.TryGetValue(session, out var sessionData))
            return;

        lock (PendingAcks)
        {
            // CMU14: Confirming a forced send does not require a second history update.
            // if (ackedTick <= sessionData.LastReceivedAck)
            if (!TryAdvanceAck(sessionData, ackedTick, _gameTiming.CurTick))
                return;

            // CMU14: sessionData.LastReceivedAck = ackedTick;
            PendingAcks.Add(session);
        }
    }

    // CMU14: Duplicate and late ACKs must not restart the recovery timer.
    internal static bool TryAdvanceAck(PvsSession session, GameTick ack, GameTick now)
    {
        // CMU14: a full snapshot can arrive after its much smaller dependent deltas.
        if (ack != GameTick.Zero && ack == session.PendingFullReceipt && ack < now)
            session.PendingFullReceipt = GameTick.Zero;

        // CMU14: an older ACK can still prove that a paused client is draining
        // its queue. Never rewind the delta baseline or count duplicates as progress.
        if (ack > session.LastReceipt && ack < now)
        {
            session.LastReceipt = ack;
            session.LastReceiptAt = now;
        }

        if (ack <= session.ConfirmedTick || ack < session.LastReceivedAck || ack >= now)
            return false;

        session.ConfirmedTick = ack;
        session.ConfirmedAt = now;
        if (ack == session.LastReceivedAck)
            return false;

        session.LastReceivedAck = ack;
        return true;
    }

    /// <summary>
    ///     Processes queued client acks in parallel
    /// </summary>
    /// <param name="histogram"></param>
    private WaitHandle? ProcessQueuedAcks()
    {
        // ProcessDisconnections has already waited for the send job and this runs on the game thread too sooo.
        // ReSharper disable InconsistentlySynchronizedField
        if (PendingAcks.Count == 0)
            return null;

        _toAck.Clear();

        foreach (var session in PendingAcks)
        {
            if (session.Status != SessionStatus.Disconnected)
                _toAck.Add(GetOrNewPvsSession(session));
        }

        PendingAcks.Clear();
        // ReSharper restore InconsistentlySynchronizedField

        if (!_async)
        {
            using var _= Histogram.WithLabels("Process Acks").NewTimer();
            _parallelManager.ProcessNow(_ackJob, _ackJob.Count);
            return null;
        }

        return _parallelManager.Process(_ackJob, _ackJob.Count);
    }

    private sealed class PvsAckJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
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

    private sealed class PvsChunkJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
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
        List<PvsIndex>? ackedEnts;

        var returnToPool = false; // CMU14: Normal history remains owned by the session.
        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;
            ackedEnts = overflowEnts;

            // Even though the acked tick might be newer, we have no guarantee that the client received the cached tick,
            // so discard it unless they happen to be equal.
            if (overflowTick != ackedTick)
            {
                _entDataListPool.Return(overflowEnts);
                DebugTools.Assert(!session.PreviouslySent.Values.Contains(overflowEnts));
                return;
            }

            returnToPool = true; // CMU14: This matching overflow list has been evicted from history.
        }
        else if (!session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
            return;

        // CMU14: ACK history only references slots already committed before this worker starts.
        var sessionData = session.DataMemory.GetSpan();
        foreach (ref var intPtr in CollectionsMarshal.AsSpan(ackedEnts))
        {
            ref var data = ref sessionData[intPtr.Index]; // CMU14
            DebugTools.AssertNotEqual(data.LastSeen, GameTick.Zero);
            DebugTools.Assert(data.LastSeen >= ackedTick); // LastSent may equal ackedTick if the packet was sent reliably.
            data.EntityLastAcked = ackedTick;
        }

        // CMU14: Normal history remains owned by the session; the retired overflow list has no remaining readers.
        if (returnToPool)
            _entDataListPool.Return(ackedEnts);

        // The client acked a tick. If they requested a full state, this ack happened some time after that, so we can safely set this to false
        session.RequestedFull = false;
    }
}
