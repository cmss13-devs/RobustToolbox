using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    /// <summary>
    /// If PVS disabled then we'll track if we've dumped all entities on the player.
    /// This way any future ticks can be orders of magnitude faster as we only send what changes.
    /// </summary>
    private HashSet<ICommonSession> _seenAllEnts = new();

    internal readonly Dictionary<ICommonSession, PvsSession> PlayerData = new();

    private List<ICommonSession> _disconnected = new();

    private PvsSession GetOrNewPvsSession(ICommonSession session)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
        {
            var memoryRegion = CreateSessionDataMemory();
            PlayerData[session] = pvsSession = new(session, memoryRegion);
        }

        return pvsSession;
    }

    internal GameState ComputeSessionState(PvsSession session)
    {
        UpdateSession(session);

        if (CullingEnabled && !session.DisableCulling)
            GetEntityStates(session);
        else
            GetAllEntityStates(session);

        _playerManager.GetPlayerStates(session.FromTick, session.PlayerStates);

        // lastAck varies with each client based on lag and such, we can't just make 1 global state and send it to everyone

        DebugTools.Assert(session.States.Select(x=> x.NetEntity).ToHashSet().Count == session.States.Count);
        var state = new GameState(
            session.FromTick,
            _gameTiming.CurTick,
            Math.Max(session.LastInput, session.LastMessage),
            session.States,
            session.PlayerStates,
            _deletedEntities);

        // CMU14: retain the normal hard limit and recover earlier if ACK progress stops.
        // session.ForceSendReliably = session.RequestedFull
        //                                   || _gameTiming.CurTick > session.LastReceivedAck + (uint) ForceAckThreshold;
        session.Delivery = SelectDelivery(session, _gameTiming.CurTick, _gameTiming.TickRate, ForceAckThreshold);

        return state;
    }

    // CMU14: Early recovery uses the same delta baseline as the next unreliable
    // updates, so any of them can get the client moving again first.
    internal static PvsDelivery SelectDelivery(PvsSession session, GameTick now, ushort tickRate, int threshold)
    {
        if (session.RequestedFull || now > session.LastReceivedAck + (uint) threshold)
            return PvsDelivery.Forced;

        // CMU14: a saturated unreliable window can discard every large delta. Use the
        // existing forced baseline path once the same baseline is at least six ticks old.
        // CMU14: if (session.SendFeedback.NeedsRecovery && now > session.LastReceivedAck + 5u)
        var localDrops = session.SendFeedback.ConsecutiveDrops;
        if (localDrops >= 5 && now > session.LastReceivedAck + 5u)
            return PvsDelivery.Forced;

        if (session.ConfirmedTick != session.LastReceivedAck || session.LastRecoveryFrom == session.LastReceivedAck)
            return PvsDelivery.Unreliable;

        // CMU14: local rejections are known losses, independent of round-trip time.
        // Retry once without advancing the client's baseline. A later delta can
        // still be applied if it arrives before the reliable packet.
        if (localDrops >= 2 && now >= session.ConfirmedAt + 2u)
            return PvsDelivery.ReliableRecovery;

        // Five missed updates at 30 Hz. Allow at least one round trip plus this grace
        // period so a large but steadily advancing ACK delay does not cause retries.
        var grace = (uint) Math.Max(2, (tickRate + 5) / 6);
        if (now < session.ConfirmedAt + grace)
            return PvsDelivery.Unreliable;

        var ping = session.Channel.Ping;
        if (ping < 0)
            return PvsDelivery.Unreliable;

        var roundTrip = (uint) ((ping * tickRate + 999) / 1000);
        return now >= session.ConfirmedTick + roundTrip + grace
            ? PvsDelivery.ReliableRecovery
            : PvsDelivery.Unreliable;
    }

    private void UpdateSession(PvsSession session)
    {
        DebugTools.AssertEqual(session.LeftView.Count, 0);
        DebugTools.AssertEqual(session.LeftViewChunkEntities.Count, 0);
        DebugTools.AssertEqual(session.PlayerStates.Count, 0);
        DebugTools.AssertEqual(session.States.Count, 0);
        DebugTools.Assert(CullingEnabled && !session.DisableCulling || session.Chunks.Count == 0);
        DebugTools.AssertNull(session.ToSend);

        session.FromTick = session.RequestedFull ? GameTick.Zero : session.LastReceivedAck;
        session.LastInput = _input.GetLastInputCommand(session.Session);
        session.LastMessage = _netEntMan.GetLastMessageSequence(session.Session);
        session.VisMask = EyeComponent.DefaultVisibilityMask;

        // Update visibility masks & viewer positions
        // TODO PVS do this before sending state.
        // I,e, we already enumerate over all eyes when computing visible chunks.
        Span<(MapCoordinates pos, float scale)> positions = stackalloc (MapCoordinates, float)[session.Viewers.Length];
        int i = 0;
        var cachedPositions = session.CMUViewPositions.Count == session.Viewers.Length; // CMU14
        foreach (var viewer in session.Viewers)
        {
            if (viewer.Comp2 != null)
                session.VisMask |= viewer.Comp2.VisibilityMask;

            // CMU14: standalone/non-culling computations still resolve their own current poses.
            if (cachedPositions)
            {
                positions[i] = session.CMUViewPositions[i];
                i++;
                continue;
            }

            var mapCoordinates = _transform.GetMapCoordinates(viewer.Owner, viewer.Comp1);
            mapCoordinates = mapCoordinates.Offset(viewer.Comp2?.Offset ?? Vector2.Zero);
            var scale = MathF.Max((viewer.Comp2?.PvsScale ?? 1), 0.1f);
            positions[i++] = (mapCoordinates, scale);
        }

        if (!CullingEnabled || session.DisableCulling)
            return;

        var chunkSet = session.ChunkSet;
        var chunks = session.Chunks;
        var distances = session.ChunkDistanceSq;

        DebugTools.AssertEqual(chunks.Count, 0);

        distances.Clear();
        distances.EnsureCapacity(chunkSet.Count);
        chunks.EnsureCapacity(chunkSet.Count);

        // Assemble list of chunks and their distances to the nearest eye.
        foreach(var chunk in chunkSet)
        {
            var dist = float.MaxValue;
            var chebDist = float.MaxValue;

            DebugTools.Assert(!chunk.UpdateQueued);
            DebugTools.Assert(!chunk.Dirty);

            foreach (var (pos, scale) in positions)
            {
                if (pos.MapId != chunk.Position.MapId)
                    continue;

                dist = Math.Min(dist, (pos.Position - chunk.Position.Position).LengthSquared());

                var relative = Vector2.Transform(pos.Position, chunk.InvWorldMatrix)  - chunk.Centre;

                relative = Vector2.Abs(relative);
                chebDist = Math.Min(chebDist, Math.Max(relative.X, relative.Y) / scale);
            }

            distances.Add(dist);
            chunks.Add((chunk, chebDist));
        }

        // Sort chunks based on distances
        CollectionsMarshal.AsSpan(distances).Sort(CollectionsMarshal.AsSpan(chunks));

        session.ToSend = _entDataListPool.Get();

        if (session.PreviouslySent.TryGetValue(_gameTiming.CurTick - 1, out var lastSent))
            session.LastSent = (_gameTiming.CurTick, lastSent);
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs e)
    {
        if (e.NewStatus == SessionStatus.Disconnected)
            _disconnected.Add(e.Session);
    }

    private void ClearSendHistory(PvsSession session)
    {
        session.StateStream?.Dispose();
        session.StateStream = null;

        if (session.Overflow != null)
            _entDataListPool.Return(session.Overflow.Value.SentEnts);
        session.Overflow = null;

        foreach (var visSet in session.PreviouslySent.Values)
        {
            _entDataListPool.Return(visSet);
        }

        session.PreviouslySent.Clear();
        session.LastSent = null;
    }
}
