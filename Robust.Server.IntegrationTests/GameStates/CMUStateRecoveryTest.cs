// CMU14: exercise loss and latency independently of the local machine's network.
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class CMUStateRecoveryTest : RobustIntegrationTest
{
    private static PvsSession Create(ResizableMemoryRegion<PvsData> memory, short ping)
    {
        var channel = Mock.Of<INetChannel>(c => c.Ping == ping);
        return new PvsSession(Mock.Of<ICommonSession>(p => p.Channel == channel), memory);
    }

    private static void Receive(PvsSession session, uint tick, uint now)
    {
        PvsSystem.RecordConfirmation(session, new GameTick(tick), new GameTick(now));
        if (tick > session.LastReceivedAck.Value)
            session.LastReceivedAck = new GameTick(tick);
    }

    [TestCase(30, 5)]
    [TestCase(60, 10)]
    public void LostBurstTriggersOneRecoveryUntilConfirmed(int rate, int grace)
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 100);
        uint now = 100 + (uint) rate / 10;
        Receive(session, 100, now);
        for (uint i = 1; i < grace; i++)
        {
            Receive(session, 100, now + i);
            Assert.That(PvsSystem.ShouldSendReliably(session, new(now + i), (ushort) rate, 60), Is.False);
        }

        now += (uint) grace;
        Assert.That(PvsSystem.ShouldSendReliably(session, new(now), (ushort) rate, 60), Is.True);
        // Reliable send advances the baseline locally, even if its fragments are delayed.
        session.LastReceivedAck = new(now);
        Receive(session, now - 1, now + 2);
        var confirmed = now + (uint) rate / 2;
        Assert.That(PvsSystem.ShouldSendReliably(session, new(confirmed - 1), (ushort) rate, 60), Is.False);
        Receive(session, now, confirmed);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(confirmed + 1), (ushort) rate, 60), Is.False);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(confirmed + (uint) grace), (ushort) rate, 60), Is.True);
    }

    [Test]
    public void UnconfirmedReliableSendKeepsOriginalFallback()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 50);
        Receive(session, 90, 92);
        session.LastReceivedAck = new(100);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(160), 30, 60), Is.False);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(161), 30, 60), Is.True);
    }

    [Test]
    public async Task ClientReceivesMovementAfterDroppedDeltas()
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
            map = server.System<SharedMapSystem>().CreateMap(out _);
            var origin = new EntityCoordinates(map, Vector2.Zero);
            server.PlayerMan.SetAttachedEntity(viewer, entities.SpawnAttachedTo(null, origin));
            server.PlayerMan.JoinGame(viewer);
            other = entities.SpawnAttachedTo(null, origin);
        });
        await RunTicksSync(server, client, 20);
        var id = entities.GetNetEntity(other);
        var dropped = 0;
        var recovered = false;
        await server.WaitPost(() =>
        {
            net.DropOutgoing = message =>
            {
                if (message is not MsgState state || recovered)
                    return false;
                if (state.ShouldSendReliably())
                {
                    recovered = true;
                    return false;
                }
                dropped++;
                return true;
            };
            server.System<SharedTransformSystem>().SetCoordinates(other, new EntityCoordinates(map, Vector2.One));
        });
        await RunTicksSync(server, client, 30);
        Assert.That(dropped, Is.GreaterThan(0));
        Assert.That(recovered, Is.True);
        await client.WaitPost(() =>
        {
            var manager = client.ResolveDependency<IEntityManager>();
            Assert.That(manager.GetComponent<TransformComponent>(manager.GetEntity(id)).LocalPosition, Is.EqualTo(Vector2.One));
        });
    }

    [Test]
    public void HighLatencyAndBriefLossKeepIndependentDeltas()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        for (uint tick = 100; tick < 400; tick++)
        {
            if (tick % 4 == 0)
                Receive(session, tick - 9, tick);
            Assert.That(PvsSystem.ShouldSendReliably(session, new(tick), 30, 60), Is.False);
        }

        session.RequestedFull = true;
        Assert.That(PvsSystem.ShouldSendReliably(session, new(400), 30, 60), Is.True);
    }

    [Test]
    public void RecoveryAllowsMeasuredRoundTripAndRespectsLowerConfiguredLimit()
    {
        using var memory = new ResizableMemoryRegion<PvsData>(3, 3);
        var session = Create(memory, 300);
        Receive(session, 100, 101);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(106), 30, 60), Is.False);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(106), 30, 5), Is.True);
        Assert.That(PvsSystem.ShouldSendReliably(session, new(114), 30, 60), Is.True);
    }
}
