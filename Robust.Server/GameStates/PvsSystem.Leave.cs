using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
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

        using var _ = Histogram.WithLabels("Process Leave").NewTimer();
        _parallelMgr.ProcessNow(_leaveJob, _leaveJob.Count);
    }

    /// <summary>
    /// Figure out what entities are no longer visible to the client. These entities are sent reliably to the client
    /// in a separate net message. This has to be called after EntityData.LastSent is updated.
    /// </summary>
    private void ProcessLeavePvs(PvsSession session)
    {
        // CMU14: a failed visibility pass is incomplete; retry a full state before sending leaves.
        if (session.StateSerializationFailed)
            return;

        if (session.DisableCulling || session.Session.Status != SessionStatus.InGame)
            return;

        // CMU14: A disconnected session no longer consumes visibility updates.
        if (session.Channel is { IsConnected: false })
            return;

        if (session.LastSent == null)
            return;

        var (toTick, lastSent) = session.LastSent.Value;

        // CMU14: committed storage stays valid until the leave job is joined before a reset.
        var sessionData = session.DataMemory.GetSpan();
        var metadata = _metadataMemory.GetSpan();
        foreach (var intPtr in CollectionsMarshal.AsSpan(lastSent))
        {
            ref var data = ref sessionData[intPtr.Index]; // CMU14
            if (data.LastSeen == toTick)
                continue;

            // CMU14: reuse the metadata already needed to choose the client's leave-message list.
            ref var meta = ref metadata[intPtr.Index];
            DebugTools.Assert(_assignedEnts.Contains(intPtr));
            if (meta.IsChunkEntity)
                session.LeftViewChunkEntities.Add(meta.NetEntity);
            else
                session.LeftView.Add(meta.NetEntity);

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
        if (session.Session.Status == SessionStatus.InGame && session.Channel != null)
            _netMan.ServerSendMessage(pvsMessage, session.Channel);

        session.LeftView.Clear();
        session.LeftViewChunkEntities.Clear();
    }

    private sealed class PvsLeaveJob(PvsSystem _pvs) : IParallelRobustJob // CMU14: retain the job instead of boxing a struct at each dispatch.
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
