using System;
using System.Threading.Tasks;
using Prometheus;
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
    // CMU14: retain scheduler inputs across joined passes, including the original exception semantics.
    private readonly ParallelOptions _cmuSerializeOptions = new();
    private Action<int> _cmuSerializeState = default!;

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = Histogram.WithLabels("Serialize States").NewTimer();
        // var opts = new ParallelOptions {MaxDegreeOfParallelism = _parallelMgr.ParallelProcessCount}; // CMU14
        _cmuSerializeOptions.MaxDegreeOfParallelism = _parallelMgr.ParallelProcessCount;
        _oldestAck = GameTick.MaxValue.Value;
        // CMU14 Begin: component membership and dirty ticks are read-only until all serialization workers join.
        _componentSelectionActive = _sessions.Length > 1;
        try
        {
            Parallel.For(-1, _sessions.Length, _cmuSerializeOptions, _cmuSerializeState); // CMU14
        }
        finally
        {
            _componentSelectionActive = false;
            ClearComponentSelections();
        }
        // CMU14 End
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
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
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data)
    {
        // CMU14 Begin: clean up both generation and serialization failures before the send jobs run.
        try
        {
            var state = ComputeSessionState(data);
            InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);
            DebugTools.AssertEqual(data.StateStream, null);

            // PVS benchmarks use dummy sessions.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (data.Session.Channel is not DummyChannel)
            {
                // CMU14: keep visibility, leave and deletion bookkeeping running every tick.
                // Only omit ordinary packets, exactly as for an unreliable network loss.
                if (PaceUnacknowledgedStates(data, _gameTiming.CurTick, _gameTiming.TickRate))
                    return;

                data.StateStream = RobustMemoryManager.GetMemoryStream();
                _serializer.SerializeDirect(data.StateStream, state);
            }
            data.StateSerializationFailed = false;
        }
        catch
        {
            data.StateStream?.Dispose();
            data.StateStream = null;
            // Reset visibility once per failure episode. Retrying a persistent failure must not
            // repeatedly clear the entire per-player entity buffer or acknowledge unsent data.
            if (!data.StateSerializationFailed)
            {
                ClearSendHistory(data);
                ClearPlayerPvsData(data);
            }
            data.StateSerializationFailed = true;
            data.RequestedFull = true;
            InterlockedHelper.Min(ref _oldestAck, data.LastReceivedAck.Value);
            throw;
        }
        finally
        {
            // Generation can throw before transferring ownership of this list into send history.
            if (data.ToSend != null)
            {
                _entDataListPool.Return(data.ToSend);
                data.ToSend = null;
            }
            ClearSessionState(data);
        }
        // CMU14 End
    }

    // CMU14: a suspended client receives its whole backlog before applying a tick.
    // Once real ACKs stop for two seconds, send at most four ordinary probes/sec
    // to stay below the stock buffer limit. Full and reliable recovery always pass.
    internal static bool PaceUnacknowledgedStates(PvsSession session, GameTick now, ushort tickRate)
    {
        if (session.Delivery != PvsDelivery.Unreliable)
            return false;

        var noReceipts = session.LastReceiptAt != GameTick.Zero && now >= session.LastReceiptAt + 2u * tickRate;
        // Later deltas can overtake a large snapshot. Leave room for its fragments, but
        // bound the slowdown in case the snapshot arrived and only its ACK was lost.
        var full = session.PendingFullReceipt;
        var waitingForSnapshot = full != GameTick.Zero && now >= full + tickRate && now < full + 5u * tickRate;
        if (!noReceipts && !waitingForSnapshot)
            return false;

        var interval = Math.Max(1u, (tickRate + 3u) / 4u);
        return now.Value % interval != 0;
    }
}
