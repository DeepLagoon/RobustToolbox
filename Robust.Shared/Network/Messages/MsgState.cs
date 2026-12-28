using System;
using System.Buffers;
using System.Diagnostics;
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
        internal bool MeasureCompression;
        internal long CompressionTicks;

        public override int EstimateBufferSize()
        {
            var uncompressedLength = (int) StateStream.Length;
            // We have no idea what the compressed size will be but we'll try and guess slightly over
            // mostly want to avoid a small initial size and then immediately copying.
            var payloadLength = uncompressedLength > CompressionThreshold
                ? Math.Max(CompressionThreshold, uncompressedLength / CompressedSizeEstimateDivisor)
                : uncompressedLength;
            var compressedLength = uncompressedLength > CompressionThreshold ? payloadLength : 0;

            return PacketSize(uncompressedLength, compressedLength);
        }

        // Message ID, both signed variable-length prefixes and the actual payload.
        internal static int PacketSize(int rawLength, int compressedLength)
        {
            return checked(1 + VariableInt32Size(rawLength) + VariableInt32Size(compressedLength)
                + (compressedLength == 0 ? rawLength : compressedLength));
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
            var rawLength = checked((int) StateStream.Length);
            if (rawLength <= CompressionThreshold)
            {
                WritePayload(buffer, rawLength, 0, StateStream.AsSpan());
                return;
            }

            var scratch = ArrayPool<byte>.Shared.Rent(ZStd.CompressBound(rawLength));
            try
            {
                var length = Compress(scratch);
                WritePayload(buffer, rawLength, length, scratch.AsSpan(0, length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        internal int Compress(byte[] scratch)
        {
            StateStream.Position = 0;
            var start = MeasureCompression ? Stopwatch.GetTimestamp() : 0;
            var length = CompressionContext.Compress2(scratch, StateStream.AsSpan());
            if (MeasureCompression)
                CompressionTicks = Stopwatch.GetTimestamp() - start;
            return length;
        }

        internal void WritePayload(NetOutgoingMessage buffer, int rawLength, int compressedLength,
            ReadOnlySpan<byte> payload)
        {
            buffer.WriteVariableInt32(rawLength);
            buffer.WriteVariableInt32(compressedLength);
            buffer.Write(payload);
            HasWritten = true;
            MsgSize = buffer.LengthBytes;
        }

        // A bulk creation delta can span an entire transport window. The server
        // paces these against real state ACKs. Ordinary deltas keep 299 delivery.
        internal const int BulkStateThreshold = 64 * 1024;

        public bool ShouldSendReliably() => ForceSendReliably || HasWritten && MsgSize >= BulkStateThreshold;

        public override NetDeliveryMethod DeliveryMethod => ShouldSendReliably()
                ? NetDeliveryMethod.ReliableUnordered
                : base.DeliveryMethod;
    }
}
