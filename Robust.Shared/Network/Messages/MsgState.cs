using System;
using System.Buffers;
using System.IO;
using Lidgren.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

#nullable disable

namespace Robust.Shared.Network.Messages
{
    public sealed class MsgState : NetMessage
    {
        // If a state is larger than this, we will compress it
        // TODO PVS make this a cvar
        // TODO PVS figure out optimal value
        public const int CompressionThreshold = 256;
        private const int CompressedSizeEstimateDivisor = 4;

        public override MsgGroups MsgGroup => MsgGroups.Entity;

        public GameState State;
        public MemoryStream StateStream;

        public ZStdCompressionContext CompressionContext;

        internal bool HasWritten;

        internal bool ForceSendReliably;

        // CMU14: server-prepared bytes let the packet allocate its exact capacity. These are not wire fields.
        private byte[] _cmuCompressedData;
        private int _cmuCompressedLength;

        internal void CMUPrepare(byte[] scratch)
        {
            if (scratch == null || StateStream.Length <= CompressionThreshold)
                return;
            _cmuCompressedLength = CompressionContext.Compress2(scratch, StateStream.AsSpan());
            _cmuCompressedData = scratch;
        }

        internal void CMUReleasePrepared() => _cmuCompressedData = null;

        public override int EstimateBufferSize()
        {
            var uncompressedLength = (int) StateStream.Length;
            // CMU14: the normal reader and compression thresholds are unchanged.
            if (_cmuCompressedData != null)
                return 1 + VariableInt32Size(uncompressedLength) + VariableInt32Size(_cmuCompressedLength) + _cmuCompressedLength;
            // We have no idea what the compressed size will be but we'll try and guess slightly over
            // mostly want to avoid a small initial size and then immediately copying.
            var payloadLength = uncompressedLength > CompressionThreshold
                ? Math.Max(CompressionThreshold, uncompressedLength / CompressedSizeEstimateDivisor)
                : uncompressedLength;
            var compressedLength = uncompressedLength > CompressionThreshold ? payloadLength : 0;

            // Message ID + two variable-length size prefixes + payload.
            return 1
                + VariableInt32Size(uncompressedLength)
                + VariableInt32Size(compressedLength)
                + payloadLength;
        }

        private static int VariableInt32Size(int value)
        {
            // Look at NetSerializer if you want to understand the zigzag.
            var zigzag = (uint) ((value << 1) ^ (value >> 31));
            var size = 1;

            while (zigzag >= 0x80)
            {
                zigzag >>= 7;
                size++;
            }

            return size;
        }

        public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
        {
            MsgSize = buffer.LengthBytes;
            var uncompressedLength = buffer.ReadVariableInt32();
            var compressedLength = buffer.ReadVariableInt32();
            MemoryStream finalStream;

            // State is compressed.
            if (compressedLength > 0)
            {
                buffer.AssertAtLeastSize(compressedLength);
                var stream = RobustMemoryManager.GetMemoryStream(compressedLength);
                buffer.ReadAlignedMemory(stream, compressedLength);

                using var decompressStream = new ZStdDecompressStream(stream);
                finalStream = RobustMemoryManager.GetMemoryStream(uncompressedLength);
                finalStream.SetLength(uncompressedLength);
                decompressStream.CopyTo(finalStream, uncompressedLength);
                finalStream.Position = 0;
            }
            // State is uncompressed.
            else
            {
                buffer.AssertAtLeastSize(uncompressedLength);
                finalStream = RobustMemoryManager.GetMemoryStream(uncompressedLength);
                buffer.ReadAlignedMemory(finalStream, uncompressedLength);
            }

            try
            {
                serializer.DeserializeDirect(finalStream, out State);
            }
            finally
            {
                finalStream.Dispose();
            }

            State.PayloadSize = uncompressedLength;
        }

        public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
        {
            buffer.WriteVariableInt32((int)StateStream.Length);

            // We compress the state.
            // CMU14: reuse the bytes already compressed for exact packet sizing.
            if (_cmuCompressedData != null)
            {
                buffer.WriteVariableInt32(_cmuCompressedLength);
                buffer.Write(_cmuCompressedData.AsSpan(0, _cmuCompressedLength));
            }
            else if (StateStream.Length > CompressionThreshold)
            {
                // var sw = Stopwatch.StartNew();
                StateStream.Position = 0;
                var buf = ArrayPool<byte>.Shared.Rent(ZStd.CompressBound((int)StateStream.Length));
                // CMU14: failed compression must not strand a rented large buffer.
                try
                {
                    var length = CompressionContext.Compress2(buf, StateStream.AsSpan());
                    buffer.WriteVariableInt32(length);
                    buffer.Write(buf.AsSpan(0, length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            // The state is sent as is.
            else
            {
                // 0 means that the state isn't compressed.
                buffer.WriteVariableInt32(0);
                buffer.Write(StateStream.AsSpan());
            }

            HasWritten = true;
            MsgSize = buffer.LengthBytes;
        }

        // CMU14: Lidgren queues unreliable fragments individually in a 128-slot window.
        // Leave half for in-flight updates. Reserve 32 bytes per fragment for the
        // transport headers (5 fixed bytes, four varints and MTU rounding).
        internal int DeliveryMtu = NetPeerConfiguration.kDefaultMTU;
        private const int UnreliableFragmentBudget = 64;
        private const int FragmentOverhead = 32;

        // Both NetManager and PVS must use the same decision after WriteToBuffer.
        // MsgSize includes the message ID and compressed data, but not encryption.
        public bool ShouldSendReliably()
        {
            return ForceSendReliably ||
                   (long) MsgSize + NetEncryption.EncryptionOverhead >
                   (long) UnreliableFragmentBudget * (DeliveryMtu - FragmentOverhead);
        }

        public override NetDeliveryMethod DeliveryMethod => ShouldSendReliably()
                ? NetDeliveryMethod.ReliableUnordered
                : base.DeliveryMethod;
    }
}
