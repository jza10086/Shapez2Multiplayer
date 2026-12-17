using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using K4os.Compression.LZ4;

namespace Shapez2Multiplayer.Networking
{
    // One instance per peer. Steam/ENet provide reliable ordered delivery, receipts
    // bound the amount in flight. A rejected send never advances the queue.
    public sealed class PeerLink
    {
        public static long Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
        public const int Block = 32 * 1024;
        public const int Header = 21;
        public const int MaxFrame = Block + Header;
        public const int MaxMessage = 256 * 1024 * 1024;
        private const uint Protocol = 0x025A5053; // SPZ, protocol 2
        private const byte Hello = 0, Data = 1, Receipt = 2, Cursor = 3;
        private const int Window = 32;
        private const int Budget = 8;
        private const int TimeoutMs = 60000;

        private readonly Func<byte[], bool, bool> send;
        private readonly Queue<Message> outgoing = new Queue<Message>();
        private readonly Dictionary<uint, byte[]> cursors = new Dictionary<uint, byte[]>();
        private byte[]? partial;
        private int queued, written, expected;
        private uint sent, confirmed, received, acknowledged, nextCursor, lastCursor;
        private bool greeted;
        private long? stalledSince;
        private long? partialSince;
        public bool Ready { get; private set; }
        public string? Failure { get; private set; }
        public bool Idle => outgoing.Count == 0 && sent == confirmed && received == acknowledged;
        public int ReceivedBytes => written;
        public int TotalBytes => partial?.Length ?? 0;

        private sealed class Message
        {
            public readonly byte[] Bytes;
            public readonly int Size;
            public int Offset;

            public Message(byte[] bytes)
            {
                Size = bytes.Length;
                Bytes = bytes;
                if (Size < 256) return;
                var buffer = new byte[LZ4Codec.MaximumOutputSize(Size)];
                int n = LZ4Codec.Encode(bytes, 0, Size, buffer, 0, buffer.Length);
                if (n > 0 && n < Size) Bytes = buffer.AsSpan(0, n).ToArray();
            }
        }

        public PeerLink(Func<byte[], bool, bool> sendFrame) => send = sendFrame;

        public void Fail(string reason) => Failure ??= reason;

        public bool Enqueue(byte[] bytes, bool transient = false)
        {
            if (Failure != null) return false;
            if (transient)
            {
                if (bytes.Length == 0 || bytes.Length > 1100) return false;
                // The host can relay several different players within one update.
                uint origin = bytes.Length >= 6 && bytes[0] == 1
                    ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)) : 0;
                if (cursors.Count >= 128 && !cursors.ContainsKey(origin)) return false;
                cursors[origin] = bytes;
                return true;
            }
            if (bytes.Length == 0 || bytes.Length > MaxMessage - queued || outgoing.Count >= 8192)
            {
                Fail("Reliable queue capacity exceeded");
                return false;
            }
            outgoing.Enqueue(new Message(bytes));
            queued += bytes.Length;
            return true;
        }

        private static byte[] Frame(byte kind, uint sequence, ReadOnlySpan<byte> payload = default,
            int offset = 0, int length = 0, int size = 0)
        {
            var frame = new byte[Header + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, Protocol);
            frame[4] = kind;
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5), sequence);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(9), offset);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(13), length);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), size);
            payload.CopyTo(frame.AsSpan(Header));
            return frame;
        }

        public void Pump(long now)
        {
            if (Failure != null) return;
            if (partial != null && now - (partialSince ??= now) > TimeoutMs)
                Fail("Incomplete transfer timed out");
            if (!Ready || !Idle)
            {
                if (now - (stalledSince ??= now) > TimeoutMs) Fail("Protocol handshake or reliable send timed out");
            }
            else stalledSince = null;
            if (Failure != null) return;
            if (!greeted)
            {
                if (!send(Frame(Hello, 0), true)) return;
                greeted = true;
            }
            if (!Ready) return;
            if (received != acknowledged)
            {
                if (!send(Frame(Receipt, received), true)) return;
                acknowledged = received;
                // Continuous one-way traffic can keep an ACK due every update.
                // A successfully flushed ACK is progress for a receive-only peer.
                if (Idle) stalledSince = null;
            }
            for (int i = 0; i < Budget && outgoing.Count > 0 && sent - confirmed < Window; i++)
            {
                Message m = outgoing.Peek();
                int n = Math.Min(Block, m.Bytes.Length - m.Offset);
                if (!send(Frame(Data, sent + 1, m.Bytes.AsSpan(m.Offset, n), m.Offset, m.Bytes.Length, m.Size), true))
                    return;
                sent++;
                m.Offset += n;
                if (m.Offset == m.Bytes.Length)
                {
                    queued -= m.Size;
                    outgoing.Dequeue();
                }
            }
            foreach (var bytes in cursors.Values) send(Frame(Cursor, ++nextCursor, bytes), false);
            cursors.Clear();
        }

        public byte[]? Receive(byte[] frame, out bool transient)
        {
            transient = false;
            if (frame.Length < Header || frame.Length > MaxFrame || BinaryPrimitives.ReadUInt32LittleEndian(frame) != Protocol)
                throw new InvalidDataException("Incompatible multiplayer protocol, install the same fork on all peers");
            byte kind = frame[4];
            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(5));
            int n = frame.Length - Header;
            if (kind == Hello && !Ready && seq == 0 && n == 0)
            {
                Ready = true;
                stalledSince = null;
                return null;
            }
            if (kind == Cursor)
            {
                if (!Ready || unchecked((int)(seq - lastCursor)) <= 0) return null;
                if (n == 0 || n > 1100) throw new InvalidDataException("Invalid transient frame");
                lastCursor = seq;
                transient = true;
                return frame.AsSpan(Header).ToArray();
            }
            if (!Ready) throw new InvalidDataException("Missing protocol handshake");
            if (kind == Receipt && n == 0 && seq - confirmed <= sent - confirmed)
            {
                if (seq != confirmed) stalledSince = null;
                confirmed = seq;
                return null;
            }
            int offset = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(9));
            int length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(13));
            int size = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(17));
            if (kind != Data || seq != received + 1 || offset != written || length <= 0 ||
                length > size || size > MaxMessage || n <= 0 || n != Math.Min(Block, length - offset) ||
                (partial != null && (size != expected || length != partial.Length)))
                throw new InvalidDataException("Invalid or out-of-order reliable frame");
            partial ??= new byte[length];
            expected = size;
            Buffer.BlockCopy(frame, Header, partial, offset, n);
            written += n;
            received = seq;
            partialSince = null;
            if (written != length) return null;
            byte[] data = partial;
            partial = null;
            written = 0;
            if (size == length) return data;
            var raw = new byte[size];
            if (LZ4Codec.Decode(data, 0, length, raw, 0, size) != size)
                throw new InvalidDataException("Invalid compressed payload");
            return raw;
        }
    }
}
