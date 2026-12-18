using System;
using System.IO;
using Lidgren.Network;
using NUnit.Framework;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared;

[TestFixture]
public sealed class MsgStateDeliveryTest
{
    [TestCase(700)]
    [TestCase(1232)]
    [TestCase(508)]
    public void WindowBoundary(int mtu)
    {
        var msg = new MsgState
        {
            DeliveryMtu = mtu,
            MsgSize = 64 * (mtu - 32) - NetEncryption.EncryptionOverhead
        };
        Assert.That(msg.DeliveryMethod, Is.EqualTo(NetDeliveryMethod.Unreliable));
        msg.MsgSize++;
        Assert.That(msg.DeliveryMethod, Is.EqualTo(NetDeliveryMethod.ReliableUnordered));
        Assert.That(msg.ShouldSendReliably(), Is.True);
    }

    [TestCase(128, false, false, false, false)]
    [TestCase(128, false, false, true, true)]
    [TestCase(4096, true, true, false, false)]
    [TestCase(624 * 1024, true, true, false, true)]
    [TestCase(624 * 1024, true, false, false, true)]
    [TestCase(624 * 1024, false, true, false, false)]
    [TestCase(624 * 1024, false, false, false, false)]
    public void UsesSerializedSize(int size, bool random, bool prepare, bool force, bool reliable)
    {
        using var stream = new MemoryStream(size);
        stream.SetLength(size);
        if (random)
            new Random(5338).NextBytes(stream.GetBuffer());

        using var context = new ZStdCompressionContext();
        var msg = new MsgState
        {
            DeliveryMtu = 700,
            StateStream = stream,
            CompressionContext = context,
            ForceSendReliably = force
        };
        if (prepare)
            msg.CMUPrepare(new byte[ZStd.CompressBound(size)]);

        var peer = new NetPeer(new NetPeerConfiguration("state-test"));
        var packet = peer.CreateMessage(msg.EstimateBufferSize());
        packet.Write((byte) 1);
        msg.WriteToBuffer(packet, null!);
        Assert.That(msg.MsgSize, Is.EqualTo(packet.LengthBytes));
        Assert.That(msg.DeliveryMethod, Is.EqualTo(reliable
            ? NetDeliveryMethod.ReliableUnordered
            : NetDeliveryMethod.Unreliable));
        msg.CMUReleasePrepared();
        Assert.That(msg.ShouldSendReliably(), Is.EqualTo(reliable));
    }
}
