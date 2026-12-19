using Lidgren.Network;
using NUnit.Framework;
using Robust.Shared.Network.Messages;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

// CMU14: precompression must retain the deployed client's packet format and delivery threshold.
public sealed class CMUStateCompressionTest
{
    // CMU14: run the actual fragment sender without a network thread draining the queue.
    // A large Z-level state must queue every fragment, even with no ACKs during the send.
    [Test]
    public void LargeStateCanQueueAll256Fragments()
    {
        var peer = new NetPeer(new NetPeerConfiguration("CMUStateDelivery")
        {
            UnreliableSizeBehaviour = NetUnreliableSizeBehaviour.NormalFragmentation
        });
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(NetPeer).GetMethod("InitializePools", flags)!.Invoke(peer, null);
        var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 12345);
        var connection = (NetConnection) Activator.CreateInstance(typeof(NetConnection), flags,
            null, new object[] { peer, endpoint }, null)!;
        typeof(NetConnection).GetMethod("InitExpandMTU", flags)!.Invoke(connection, new object[] { 0d });
        typeof(NetConnection).GetField("m_status", flags)!.SetValue(connection, NetConnectionStatus.Connected);

        var payload = new byte[126000];
        new Random(14).NextBytes(payload);
        using var stream = new MemoryStream(payload, 0, payload.Length, false, true);
        using var compression = new ZStdCompressionContext();
        var state = new MsgState { StateStream = stream, CompressionContext = compression };
        state.CMUPrepare(new byte[ZStd.CompressBound(payload.Length)]);
        var packet = peer.CreateMessage(state.EstimateBufferSize());
        packet.Write((byte) 42);
        state.WriteToBuffer(packet, null!);
        state.CMUReleasePrepared();

        var method = state.DeliveryMethod;
        var result = peer.SendMessage(packet, connection, method);
        connection.GetSendQueueInfo(method, 0, out var window, out var free);
        TestContext.Out.WriteLine($"{method} {result}, MTU {connection.CurrentMTU}, window {window}, queued {window - free}");
        Assert.That(window - free, Is.EqualTo(256));
        Assert.That(result, Is.EqualTo(NetSendResult.Queued));
        Assert.That(method, Is.EqualTo(NetDeliveryMethod.ReliableUnordered));
    }

    // CMU14: preserve the old boundary and allow explicit recovery even for small states.
    [TestCase(0, false, NetDeliveryMethod.Unreliable)]
    [TestCase(1, false, NetDeliveryMethod.ReliableUnordered)]
    [TestCase(-1, true, NetDeliveryMethod.ReliableUnordered)]
    public void DeliveryUsesFinalPacketSize(int extraBytes, bool forced, NetDeliveryMethod expected)
    {
        using var stream = new MemoryStream(new byte[1], 0, 1, false, true);
        var state = new MsgState { StateStream = stream, ForceSendReliably = forced };
        var peer = new NetPeer(new NetPeerConfiguration("CMUStateBoundary"));
        var packet = peer.CreateMessage(NetPeerConfiguration.kDefaultMTU);
        // One byte each for the two length fields and the uncompressed payload.
        packet.Write(new byte[MsgState.ReliableThreshold + extraBytes - 3]);
        state.WriteToBuffer(packet, null!);
        Assert.That(packet.LengthBytes, Is.EqualTo(MsgState.ReliableThreshold + extraBytes));
        Assert.That(state.DeliveryMethod, Is.EqualTo(expected));
    }

    [TestCase(256, false)]
    [TestCase(257, false)]
    [TestCase(32768, true)]
    public void PreparedPacketMatchesOriginalWriter(int size, bool random)
    {
        var payload = new byte[size];
        if (random)
            new System.Random(14).NextBytes(payload);
        using var stream = new MemoryStream(payload, 0, payload.Length, false, true);
        using var compression = new ZStdCompressionContext();
        var original = new MsgState { StateStream = stream, CompressionContext = compression };
        var prepared = new MsgState { StateStream = stream, CompressionContext = compression };
        prepared.CMUPrepare(new byte[ZStd.CompressBound(size)]);
        var peer = new NetPeer(new NetPeerConfiguration("CMUPacketCompatibility"));
        var oldPacket = peer.CreateMessage(original.EstimateBufferSize());
        var newPacket = peer.CreateMessage(prepared.EstimateBufferSize());
        oldPacket.Write((byte) 42);
        newPacket.Write((byte) 42);
        original.WriteToBuffer(oldPacket, null!);
        prepared.WriteToBuffer(newPacket, null!);

        Assert.That(newPacket.Data.AsSpan(0, newPacket.LengthBytes).ToArray(),
            Is.EqualTo(oldPacket.Data.AsSpan(0, oldPacket.LengthBytes).ToArray()));
        Assert.That(newPacket.LengthBytes, Is.EqualTo(prepared.EstimateBufferSize()));
        Assert.That(prepared.DeliveryMethod, Is.EqualTo(original.DeliveryMethod));
    }
}
