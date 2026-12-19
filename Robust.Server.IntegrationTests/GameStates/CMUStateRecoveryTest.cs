// CMU14: exercise loss and latency independently of the local machine's network.
using System.Numerics;
using Lidgren.Network; // CMU14
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class CMUStateRecoveryTest : RobustIntegrationTest
{
    // CMU14: a paused client drains queued packets before it can run its first application tick.
    [TestCase(60, 750)]
    [TestCase(5, 1050)]
    public async Task PausedClientResumesWithoutOverflowOrLostMovement(int threshold, int ticks)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var net = server.ResolveDependency<IntegrationNetManager>();
        var states = server.ResolveDependency<IServerGameStateManager>();
        var entities = server.ResolveDependency<IEntityManager>();
        var viewer = server.ResolveDependency<ISharedPlayerManager>().Sessions.Single();
        EntityUid other = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, threshold);
            var map = server.System<SharedMapSystem>().CreateMap(out _);
            var origin = new EntityCoordinates(map, Vector2.Zero);
            server.PlayerMan.SetAttachedEntity(viewer, entities.SpawnAttachedTo(null, origin));
            server.PlayerMan.JoinGame(viewer);
            other = entities.SpawnAttachedTo(null, origin);
        });
        await RunTicksSync(server, client, 20);
        var id = entities.GetNetEntity(other);
        var requests = 0;
        var sent = 0;
        await server.WaitPost(() =>
        {
            states.ClientRequestFull += (_, _, _) => requests++;
            net.DropOutgoing = message =>
            {
                if (message is MsgState)
                    sent++;
                return false;
            };
        });
        await server.WaitRunTicks(ticks - 50);
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetLocalPosition(other, Vector2.One));
        await server.WaitRunTicks(50);
        var backlog = sent;
        await client.WaitRunTicks(1);
        var processor = client.ResolveDependency<Robust.Client.GameStates.IClientGameStateManager>();
        TestContext.Out.WriteLine($"Sent {backlog}, buffered {processor.StateCount}, applicable {processor.GetApplicableStateCount()}");
        await RunTicksSync(server, client, 30);
        Assert.That(requests, Is.Zero, "Resuming should not overflow the stock client buffer.");
        Assert.That(backlog, Is.LessThan(512));
        Assert.That(sent - backlog, Is.GreaterThanOrEqualTo(28), "ACK progress restores normal sends.");
        var clientEntities = client.ResolveDependency<IEntityManager>();
        var transform = clientEntities.GetComponent<TransformComponent>(clientEntities.GetEntity(id));
        Assert.That(transform.LocalPosition, Is.EqualTo(Vector2.One));
    }

    // CMU14: receipt progress must be isolated by connection and independent of forced baselines.
    [Test]
    public void OnlyRealReceiptProgressEndsPacing()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var stalled = Create(memory, 50);
        var other = Create(memory, 50);
        PvsSystem.TryAdvanceAck(stalled, new(100), new(101));
        stalled.LastReceivedAck = new(160);
        Assert.That(PvsSystem.TryAdvanceAck(stalled, new(100), new(161)), Is.False);
        Assert.That(PvsSystem.TryAdvanceAck(stalled, new(162), new(161)), Is.False);
        Assert.That(PvsSystem.PaceUnacknowledgedStates(stalled, new(161), 30), Is.True);
        Assert.That(PvsSystem.PaceUnacknowledgedStates(other, new(161), 30), Is.False);
        stalled.Delivery = PvsDelivery.Forced;
        Assert.That(PvsSystem.PaceUnacknowledgedStates(stalled, new(161), 30), Is.False);
        stalled.Delivery = PvsDelivery.ReliableRecovery;
        Assert.That(PvsSystem.PaceUnacknowledgedStates(stalled, new(161), 30), Is.False);
        stalled.Delivery = PvsDelivery.Unreliable;
        Assert.That(PvsSystem.TryAdvanceAck(stalled, new(152), new(162)), Is.False);
        Assert.That(PvsSystem.PaceUnacknowledgedStates(stalled, new(162), 30), Is.False);
        Assert.That(stalled.LastReceivedAck, Is.EqualTo(new GameTick(160)));
    }

    // CMU14: a later delta can arrive first, and the full-state ACK can itself be lost.
    [Test]
    public void DelayedFullReceiptDoesNotRewindNewerDeltas()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 50);
        session.PendingFullReceipt = new(100);
        PvsSystem.TryAdvanceAck(session, new(130), new(131));
        Assert.That(PvsSystem.PaceUnacknowledgedStates(session, new(131), 30), Is.True);
        Assert.That(PvsSystem.TryAdvanceAck(session, new(100), new(132)), Is.False);
        Assert.That(PvsSystem.PaceUnacknowledgedStates(session, new(132), 30), Is.False);
        Assert.That(session.LastReceivedAck, Is.EqualTo(new GameTick(130)));
        session.PendingFullReceipt = new(150);
        PvsSystem.TryAdvanceAck(session, new(299), new(300));
        Assert.That(PvsSystem.PaceUnacknowledgedStates(session, new(300), 30), Is.False);
    }

    private static PvsSession Create(ResizableMemoryRegion<PvsData> memory, short ping)
    {
        var channel = Mock.Of<INetChannel>(c => c.Ping == ping);
        return new PvsSession(Mock.Of<ICommonSession>(p => p.Channel == channel), memory);
    }

    // CMU14
    [Test]
    public void LocalDropsAccelerateOnlyTheBlockedSession()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        var healthy = Create(memory, 300);
        session.LastReceivedAck = healthy.LastReceivedAck = new(100);
        for (var i = 0; i < 4; i++)
            session.SendFeedback.Record(true);
        Assert.That(PvsSystem.SelectDelivery(session, new(106), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        session.SendFeedback.Record(true);
        Assert.That(PvsSystem.SelectDelivery(session, new(105), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.SelectDelivery(session, new(106), 30, 60), Is.EqualTo(PvsDelivery.Forced));
        Assert.That(PvsSystem.SelectDelivery(healthy, new(106), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        session.SendFeedback.Record(false);
        Assert.That(PvsSystem.SelectDelivery(session, new(107), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
    }

    // CMU14: ordinary ACK progress must still suppress early retries on slow links.
    [Test]
    public void LocalRetryRequiresStalledAckAndRunsOncePerConfirmedBaseline()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        PvsSystem.TryAdvanceAck(session, new(100), new(109));
        session.SendFeedback.Record(true);
        Assert.That(PvsSystem.SelectDelivery(session, new(111), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        session.SendFeedback.Record(true);
        PvsSystem.TryAdvanceAck(session, new(101), new(111));
        Assert.That(PvsSystem.SelectDelivery(session, new(112), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.SelectDelivery(session, new(113), 30, 60), Is.EqualTo(PvsDelivery.ReliableRecovery));
        session.LastRecoveryFrom = session.LastReceivedAck;
        Assert.That(PvsSystem.SelectDelivery(session, new(114), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
    }

    [TestCase(30, 5)]
    [TestCase(60, 10)]
    public void LostBurstTriggersOneRecoveryUntilConfirmed(int rate, int grace)
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 100);
        uint now = 100 + (uint) rate / 10;
        Assert.That(PvsSystem.TryAdvanceAck(session, new(100), new(now)), Is.True);
        for (uint i = 1; i < grace; i++)
        {
            Assert.That(PvsSystem.TryAdvanceAck(session, new(100), new(now + i)), Is.False);
            Assert.That(PvsSystem.SelectDelivery(session, new(now + i), (ushort) rate, 60), Is.EqualTo(PvsDelivery.Unreliable));
        }

        now += (uint) grace;
        Assert.That(PvsSystem.SelectDelivery(session, new(now), (ushort) rate, 60), Is.EqualTo(PvsDelivery.ReliableRecovery));
        session.LastRecoveryFrom = session.LastReceivedAck;
        var confirmed = now + (uint) rate / 2;
        Assert.That(PvsSystem.SelectDelivery(session, new(confirmed - 1), (ushort) rate, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.TryAdvanceAck(session, new(now + 1), new(confirmed)), Is.True);
        Assert.That(PvsSystem.TryAdvanceAck(session, new(now), new(confirmed + 1)), Is.False);
        Assert.That(PvsSystem.SelectDelivery(session, new(confirmed + 1), (ushort) rate, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.SelectDelivery(session, new(confirmed + (uint) grace), (ushort) rate, 60), Is.EqualTo(PvsDelivery.ReliableRecovery));
    }

    [Test]
    public void UnconfirmedReliableSendKeepsOriginalFallback()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 50);
        PvsSystem.TryAdvanceAck(session, new(90), new(92));
        session.LastReceivedAck = new(100);
        Assert.That(PvsSystem.SelectDelivery(session, new(160), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.SelectDelivery(session, new(161), 30, 60), Is.EqualTo(PvsDelivery.Forced));
    }

    [Test]
    public void OnlyRealProgressRearmsAfterForcedSend()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 50);
        session.LastReceivedAck = new(100);
        Assert.That(PvsSystem.TryAdvanceAck(session, new(99), new(101)), Is.False);
        Assert.That(PvsSystem.TryAdvanceAck(session, new(102), new(102)), Is.False);
        Assert.That(PvsSystem.TryAdvanceAck(session, new(104), new(103)), Is.False);
        Assert.That(session.LastReceivedAck, Is.EqualTo(new GameTick(100)));
        Assert.That(session.ConfirmedTick, Is.EqualTo(GameTick.Zero));

        // The reliable send has already queued history processing for tick 100.
        Assert.That(PvsSystem.TryAdvanceAck(session, new(100), new(104)), Is.False);
        Assert.That(session.ConfirmedTick, Is.EqualTo(new GameTick(100)));
        Assert.That(PvsSystem.SelectDelivery(session, new(109), 30, 60), Is.EqualTo(PvsDelivery.ReliableRecovery));
    }

    [TestCase(7, true, 1)]   // Ordinary updates resume before the reliable recovery arrives.
    [TestCase(15, false, 2)] // Only reliable recovery packets get through.
    [TestCase(15, true, 1)]  // No ACKs at all. Do not flood the connection with retries.
    // CMU14: local saturation immediately, or after losing the first recovery in transit.
    // CMU14: [TestCase(15, false, 1, true)]
    [TestCase(15, false, 2, true)]
    [TestCase(2, false, 1, true)] // The next ordinary delta must work even if the retry is delayed.
    [TestCase(15, true, 2, true)]
    public async Task ClientReceivesMovementAfterDroppedDeltas(int lostTicks, bool withholdRecovery, int expectedReliable,
        bool localDrops = false)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var net = server.ResolveDependency<IntegrationNetManager>();
        var entities = server.ResolveDependency<IEntityManager>();
        var viewer = server.ResolveDependency<ISharedPlayerManager>().Sessions.Single();
        EntityUid other = default;
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            // Keep the simulated loss window aligned with server ticks.
            server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.NetPvsAsync, false);
            map = server.System<SharedMapSystem>().CreateMap(out _);
            var origin = new EntityCoordinates(map, Vector2.Zero);
            server.PlayerMan.SetAttachedEntity(viewer, entities.SpawnAttachedTo(null, origin));
            server.PlayerMan.JoinGame(viewer);
            other = entities.SpawnAttachedTo(null, origin);
        });
        await RunTicksSync(server, client, 20);
        var id = entities.GetNetEntity(other);
        var manager = client.ResolveDependency<IEntityManager>();
        var transform = manager.GetComponent<TransformComponent>(manager.GetEntity(id));
        Assert.That(transform.LocalPosition, Is.EqualTo(Vector2.Zero));
        var sent = 0;
        var reliable = 0;
        var forced = 0; // CMU14
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>().PlayerData[viewer]; // CMU14
            net.DropOutgoing = message =>
            {
                if (message is not MsgState state)
                    return false;
                sent++;
                // CMU14: simulate Lidgren's local result separately from loss in transit.
                if (localDrops)
                {
                    // Lose packets in transit until the ordinary recovery, if requested.
                    // Then reject unreliable sends locally until the forced baseline arrives.
                    var blocked = !withholdRecovery || reliable > 0;
                    var rejected = blocked && forced == 0 && sent <= lostTicks && !state.ShouldSendReliably();
                    state.RecordSendResult(rejected ? NetSendResult.Dropped : NetSendResult.Sent);
                    if (pvs.Delivery == PvsDelivery.Forced)
                        forced++;
                    if (state.ShouldSendReliably())
                        reliable++;
                    return forced == 0 && (sent <= lostTicks || state.ShouldSendReliably());
                }

                if (state.ShouldSendReliably())
                {
                    reliable++;
                    return withholdRecovery;
                }

                return sent <= lostTicks;
            };
            server.System<SharedTransformSystem>().SetCoordinates(other, new EntityCoordinates(map, Vector2.One));
        });
        await RunTicksSync(server, client, 15);
        Assert.That(sent, Is.EqualTo(15));
        Assert.That(reliable, Is.EqualTo(expectedReliable));
        if (localDrops) // CMU14
        {
            Assert.That(forced, Is.EqualTo(lostTicks == 2 ? 0 : 1));
            await RunTicksSync(server, client, 10);
        }
        else if (withholdRecovery && lostTicks == sent)
        {
            Assert.That(transform.LocalPosition, Is.EqualTo(Vector2.Zero));
            await RunTicksSync(server, client, 10);
        }

        Assert.That(transform.LocalPosition, Is.EqualTo(Vector2.One));
    }

    [Test]
    public void HighLatencyAndBriefLossKeepIndependentDeltas()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        for (uint tick = 100; tick < 400; tick++)
        {
            if (tick % 4 == 0)
                PvsSystem.TryAdvanceAck(session, new(tick - 9), new(tick));
            Assert.That(PvsSystem.SelectDelivery(session, new(tick), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        }

        session.RequestedFull = true;
        Assert.That(PvsSystem.SelectDelivery(session, new(400), 30, 60), Is.EqualTo(PvsDelivery.Forced));
    }

    [Test]
    public void RecoveryAllowsMeasuredRoundTripAndRespectsLowerConfiguredLimit()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        PvsSystem.TryAdvanceAck(session, new(100), new(101));
        Assert.That(PvsSystem.SelectDelivery(session, new(106), 30, 60), Is.EqualTo(PvsDelivery.Unreliable));
        Assert.That(PvsSystem.SelectDelivery(session, new(106), 30, 5), Is.EqualTo(PvsDelivery.Forced));
        Assert.That(PvsSystem.SelectDelivery(session, new(114), 30, 60), Is.EqualTo(PvsDelivery.ReliableRecovery));
    }
}
