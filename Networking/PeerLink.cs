using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using K4os.Compression.LZ4;
using Shapez2Multiplayer.Packets;

namespace Shapez2Multiplayer.Networking
{
    // Commands and bulk transfers have independent flow control. Order numbers
    // preserve causality across channels even when a small command arrives first.
    public sealed class PeerLink
    {
        public static long Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
        public const string Version = "5";
        public const int Block = 32 * 1024;
        public const int BulkBlock = 4096;
        private const int ControlHeader = 9, ShortHeader = 13, ShortLimit = 1100;
        public const int Header = 25;
        public const int MaxFrame = Block + Header;
        public const int MaxMessage = 256 * 1024 * 1024;
        private const uint Protocol = 0x055A5053; // SPZ, protocol 5
        private const byte Hello = 0, Data = 1, Receipt = 2, Cursor = 3, Bulk = 4, BulkReceipt = 5, Repeat = 6, Probe = 7,
            ShortData = 8, ShortBulk = 9;
        private const int Window = 32;
        private const int Budget = 8;
        private const int TimeoutMs = 60000;

        private readonly Func<byte[], bool, bool> send;
        internal readonly LinkMetrics Metrics = new LinkMetrics();
        private readonly bool monitor;
        private readonly Func<int>? ping;
        private bool protectSteps = true;
        internal bool Stable => NetworkPreference.PreferStable || Metrics.RemoteStable;
        private long nextProbe;
        private uint probeSequence;
        private readonly bool repeatSmallCommands;
        private readonly List<(Message message, uint sequence)> repeats = new List<(Message, uint)>();
        private readonly Dictionary<uint, byte[]> early = new Dictionary<uint, byte[]>();
        private readonly Lane commands = new Lane(Data, Receipt, Block);
        private readonly Lane bulk = new Lane(Bulk, BulkReceipt, BulkBlock);
        private readonly Dictionary<uint, byte[]> cursors = new Dictionary<uint, byte[]>();
        private readonly Dictionary<(uint, Packet), byte[]> previews = new Dictionary<(uint, Packet), byte[]>();
        private readonly Dictionary<uint, byte[]> waiting = new Dictionary<uint, byte[]>();
        private int queued, waitingBytes;
        private uint outgoingOrder, incomingOrder, nextCursor, lastCursor;
        private bool greeted;
        private long nextPreview;
        private long? handshakeSince, gapSince;
        public bool Ready { get; private set; }
        public string? Failure { get; private set; }
        public bool Idle => commands.Idle && bulk.Idle && waiting.Count == 0 && early.Count == 0;
        // Snapshots are optional until an order number is assigned. Skip
        // congested peers rather than building up a history of obsolete states.
        internal bool CanCheckpoint => Ready && Failure == null && bulk.Queue.Count == 0 &&
            bulk.Sent - bulk.Confirmed < Window / 2 && queued < Block && commands.Sent - commands.Confirmed < Window;
        public int ReceivedBytes => commands.Written;
        public int TotalBytes => commands.Partial?.Length ?? 0;
        internal static bool IsProbe(byte[] frame) => frame[4] == Probe;
        public static bool IsBulk(byte[] frame) => frame[4] == Bulk || frame[4] == BulkReceipt || frame[4] == ShortBulk;

        private sealed class Lane
        {
            public readonly byte Kind, Ack;
            public readonly int Slice;
            public readonly Queue<Message> Queue = new Queue<Message>();
            public uint Sent, Confirmed, Received, Acknowledged, Order;
            public byte[]? Partial;
            public int Written, Expected;
            public long? StalledSince, PartialSince;
            public bool Idle => Queue.Count == 0 && Sent == Confirmed && Received == Acknowledged && Partial == null;

            public Lane(byte kind, byte ack, int slice)
            {
                Kind = kind;
                Ack = ack;
                Slice = slice;
            }
        }

        private sealed class Message
        {
            public readonly byte[] Bytes;
            public readonly int Size;
            public readonly uint Order;
            public int Offset;

            public Message(byte[] bytes, uint order, bool checkpoint = false)
            {
                Order = order;
                Size = bytes.Length;
                Bytes = bytes;
                if (Size < 256) return;
                var buffer = new byte[LZ4Codec.MaximumOutputSize(Size)];
                // Only bounded, infrequent factory states use the denser
                // encoder. Interactive edits and join snapshots keep fast LZ4.
                var level = checkpoint && Size <= FactoryStatePacket.Limit + 2 ? LZ4Level.L03_HC : LZ4Level.L00_FAST;
                int n = LZ4Codec.Encode(bytes, 0, Size, buffer, 0, buffer.Length, level);
                if (n > 0 && n < Size) Bytes = buffer.AsSpan(0, n).ToArray();
            }
        }

        public PeerLink(Func<byte[], bool, bool> sendFrame, bool repeatSmallCommands = false, bool monitor = false, Func<int>? ping = null)
        {
            this.monitor = monitor;
            this.ping = ping;
            send = (frame, reliable) =>
            {
                if (!sendFrame(frame, reliable)) return false;
                Metrics.Sent(frame.Length);
                return true;
            };
            this.repeatSmallCommands = repeatSmallCommands;
        }

        // Only single, uncompressed edits and simulation steps may be repeated.
        private static bool CanRepeat(ReadOnlySpan<byte> data) =>
            data.Length >= 2 && data.Length < 256 && data[0] == 0 &&
            (data[1] == (byte)Packet.PlayerAction || data[1] == (byte)Packet.SimulationStep);

        public void Fail(string reason) => Failure ??= reason;

        private static uint Origin(byte[] bytes) => bytes.Length >= 6 && bytes[0] == 1
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1)) : 0;

        public bool EnqueuePacket(byte[] bytes, Packet type)
        {
            if (Failure != null) return false;
            if (type == Packet.Cursor) return Enqueue(bytes, true);
            if (IsCoalesced(type))
            {
                // Superseded visual state should never take space from edits.
                var key = (Origin(bytes), type);
                if (bytes.Length > Block + 8 || (previews.Count >= 128 && !previews.ContainsKey(key))) return false;
                previews[key] = bytes;
                return true;
            }
            if (type == Packet.FactoryState) return CanCheckpoint && Queue(bytes, bulk, checkpoint: true);
            return Queue(bytes, type == Packet.PlayerAction && bytes.Length > PredictionWindow.MaxBody ? bulk : commands);
        }

        private static bool IsCoalesced(Packet type) => type == Packet.PlacementIndicatorData ||
            type == Packet.UpdateBuildingMassSelection || type == Packet.UpdateIslandMassSelection;

        public bool Enqueue(byte[] bytes, bool transient = false)
        {
            if (Failure != null) return false;
            if (!transient) return Queue(bytes, commands);
            if (bytes.Length == 0 || bytes.Length > 1100) return false;
            uint origin = Origin(bytes);
            if (cursors.Count >= 128 && !cursors.ContainsKey(origin)) return false;
            cursors[origin] = bytes;
            return true;
        }

        private bool Queue(byte[] bytes, Lane lane, bool checkpoint = false)
        {
            if (bytes.Length == 0 || bytes.Length > MaxMessage - queued || commands.Queue.Count + bulk.Queue.Count >= 8192)
            {
                Fail("Reliable queue capacity exceeded");
                return false;
            }
            lane.Queue.Enqueue(new Message(bytes, checked(++outgoingOrder), checkpoint));
            queued += bytes.Length;
            return true;
        }

        private static int HeaderSize(byte kind) => kind switch
        {
            Data => Header,
            Bulk => Header,
            ShortData => ShortHeader,
            ShortBulk => ShortHeader,
            _ => ControlHeader
        };

        // Small, uncompressed messages carry their size implicitly. Both
        // layouts retain the lane sequence and global order across mode changes.
        private static byte[] Frame(byte kind, uint sequence, ReadOnlySpan<byte> payload = default,
            int offset = 0, int length = 0, int size = 0, uint order = 0)
        {
            int header = HeaderSize(kind);
            var frame = new byte[header + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, Protocol);
            frame[4] = kind;
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5), sequence);
            if (header == Header)
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(9), offset);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(13), length);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), size);
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(21), order);
            }
            else if (header == ShortHeader) BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(9), order);
            payload.CopyTo(frame.AsSpan(header));
            return frame;
        }

        public void Pump(long now)
        {
            if (Failure != null) return;
            if (!Ready && now - (handshakeSince ??= now) > TimeoutMs)
            {
                Fail("Protocol handshake timed out");
                return;
            }
            if (!greeted)
            {
                if (!send(Frame(Hello, 0), true)) return;
                greeted = true;
            }
            if (!Ready) return;
            if (waiting.Count > 0 && now - (gapSince ??= now) > TimeoutMs)
            {
                Fail("Missing ordered command");
                return;
            }
            Metrics.UpdateRates(now);
            if (monitor && now >= nextProbe)
            {
                nextProbe = now + LinkMetrics.Interval;
                Span<byte> sample = stackalloc byte[13];
                BinaryPrimitives.WriteInt64LittleEndian(sample, Metrics.SimulationTicks);
                BinaryPrimitives.WriteUInt32LittleEndian(sample.Slice(8), unchecked((uint)now));
                sample[12] = (byte)(NetworkPreference.PreferStable ? 1 : 0);
                var probe = Frame(Probe, probeSequence + 1, sample);
                // Keep the duplicate during warm-up, on long routes, or when
                // the recent probes indicate loss or appreciable jitter.
                protectSteps = Metrics.Loss(now) != 0 || Metrics.JitterMs > 8 || ping?.Invoke() >= 80;
                if (send(probe, false)) probeSequence++;
            }
            // Send once in the next update, so the two copies are in different
            // UDP datagrams. A loss of the repeat needs no recovery.
            foreach (var (message, sequence) in repeats)
                if (unchecked((int)(sequence - commands.Confirmed)) > 0)
                    send(Frame(Repeat, message.Order, message.Bytes), false);
            repeats.Clear();
            PumpLane(commands, now);
            if (Failure != null) return;
            foreach (var bytes in cursors.Values) send(Frame(Cursor, ++nextCursor, bytes), false);
            cursors.Clear();
            if (now >= nextPreview && previews.Count > 0 && bulk.Queue.Count == 0 && bulk.Sent - bulk.Confirmed < Window)
            {
                foreach (var bytes in previews.Values)
                {
                    if (bytes.Length > MaxMessage - queued) break;
                    bulk.Queue.Enqueue(new Message(bytes, 0));
                    queued += bytes.Length;
                }
                previews.Clear();
                nextPreview = now + (Stable ? 200 : 100);
            }
            PumpLane(bulk, now);
        }

        private void PumpLane(Lane lane, long now)
        {
            if (lane.Partial != null && now - (lane.PartialSince ??= now) > TimeoutMs)
            {
                Fail("Incomplete transfer timed out");
                return;
            }
            if (lane.Queue.Count != 0 || lane.Sent != lane.Confirmed || lane.Received != lane.Acknowledged)
            {
                if (now - (lane.StalledSince ??= now) > TimeoutMs)
                {
                    Fail("Reliable send timed out");
                    return;
                }
            }
            else lane.StalledSince = null;
            if (lane.Received != lane.Acknowledged)
            {
                if (!send(Frame(lane.Ack, lane.Received), true)) return;
                lane.Acknowledged = lane.Received;
                if (lane.Sent == lane.Confirmed && lane.Queue.Count == 0) lane.StalledSince = null;
            }
            int budget = lane == bulk && Stable ? Budget / 2 : Budget;
            for (int i = 0; i < budget && lane.Queue.Count > 0 && lane.Sent - lane.Confirmed < Window; i++)
            {
                Message m = lane.Queue.Peek();
                int n = Math.Min(lane.Slice, m.Bytes.Length - m.Offset);
                byte kind = m.Offset == 0 && n == m.Size && n <= ShortLimit
                    ? (lane == commands ? ShortData : ShortBulk) : lane.Kind;
                if (!send(Frame(kind, lane.Sent + 1, m.Bytes.AsSpan(m.Offset, n),
                    m.Offset, m.Bytes.Length, m.Size, m.Order), true)) return;
                lane.Sent++;
                m.Offset += n;
                if (m.Offset == m.Bytes.Length)
                {
                    if (repeatSmallCommands && lane == commands && m.Size < 256 && CanRepeat(m.Bytes) &&
                        (m.Bytes[1] == (byte)Packet.PlayerAction || Stable || protectSteps))
                        repeats.Add((m, lane.Sent));
                    queued -= m.Size;
                    lane.Queue.Dequeue();
                }
            }
        }

        public byte[]? Receive(byte[] frame, out bool transient)
        {
            transient = false;
            if (frame.Length < ControlHeader || frame.Length > MaxFrame || BinaryPrimitives.ReadUInt32LittleEndian(frame) != Protocol)
                throw new InvalidDataException("Incompatible multiplayer protocol, install the same fork on all peers");
            Metrics.Received(frame.Length);
            byte kind = frame[4];
            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(5));
            int header = HeaderSize(kind);
            int n = frame.Length - header;
            if (n < 0 || kind > ShortBulk) throw new InvalidDataException("Invalid transport header");
            if (kind == Hello && !Ready && seq == 0 && n == 0)
            {
                Ready = true;
                return null;
            }
            if (kind == Probe)
            {
                if (n != 13 || frame[21] > 1) throw new InvalidDataException("Invalid network probe");
                if (Ready && monitor) Metrics.Observe(seq, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(17)),
                    Now, BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(9)), frame[21] == 1);
                return null;
            }
            if (kind == Cursor)
            {
                if (!Ready || unchecked((int)(seq - lastCursor)) <= 0) return null;
                if (n == 0 || n > 1100) throw new InvalidDataException("Invalid transient frame");
                lastCursor = seq;
                transient = true;
                return frame.AsSpan(header).ToArray();
            }
            // ENet may hold an entire reliable channel while retrying one lost
            // datagram. Accept only the exact next command, never skip a gap.
            // The original still drives reliable ACKs and verifies the copy.
            if (kind == Repeat)
            {
                if (!Ready || !repeatSmallCommands || seq != incomingOrder + 1 || early.Count >= Window) return null;
                if (!CanRepeat(frame.AsSpan(header))) throw new InvalidDataException("Invalid command repeat");
                byte[] copy = frame.AsSpan(header).ToArray();
                early.Add(seq, copy);
                incomingOrder = seq;
                gapSince = null;
                return copy;
            }
            if (!Ready) throw new InvalidDataException("Missing protocol handshake");
            Lane lane = IsBulk(frame) ? bulk : commands;
            if (kind == lane.Ack && n == 0 && seq - lane.Confirmed <= lane.Sent - lane.Confirmed)
            {
                if (seq != lane.Confirmed) lane.StalledSince = null;
                lane.Confirmed = seq;
                return null;
            }
            bool compact = header == ShortHeader;
            if (header == ControlHeader || (compact && n > ShortLimit))
                throw new InvalidDataException("Invalid reliable frame type or size");
            uint order = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(header - 4));
            int offset = compact ? 0 : BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(9));
            int length = compact ? n : BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(13));
            int size = compact ? n : BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(17));
            if (seq != lane.Received + 1 || offset != lane.Written || length <= 0 ||
                length > size || size > MaxMessage || n <= 0 || n != Math.Min(lane.Slice, length - offset) ||
                (order == 0 && (lane != bulk || size > Block + 8)) ||
                (lane.Partial != null && (size != lane.Expected || length != lane.Partial.Length || order != lane.Order)))
                throw new InvalidDataException("Invalid or out-of-order reliable frame");
            lane.Partial ??= new byte[length];
            lane.Expected = size;
            lane.Order = order;
            Buffer.BlockCopy(frame, header, lane.Partial, offset, n);
            lane.Written += n;
            lane.Received = seq;
            lane.PartialSince = null;
            if (order == incomingOrder + 1) gapSince = null;
            if (lane.Written != length) return null;
            byte[] data = lane.Partial;
            lane.Partial = null;
            lane.Written = 0;
            if (size != length)
            {
                var raw = new byte[size];
                if (LZ4Codec.Decode(data, 0, length, raw, 0, size) != size)
                    throw new InvalidDataException("Invalid compressed payload");
                data = raw;
            }
            if (order == 0)
            {
                if (!IsCoalesced(PacketExtensions.PacketFromData(data))) throw new InvalidDataException("Illegal preview bypass");
                return data;
            }
            if (lane == commands && early.Remove(order, out var copySeen))
            {
                if (!copySeen.AsSpan().SequenceEqual(data)) throw new InvalidDataException("Inconsistent command repeat");
                return null;
            }
            if (order == incomingOrder + 1)
            {
                incomingOrder = order;
                return data;
            }
            if (order <= incomingOrder || order - incomingOrder > 4096 || size > MaxMessage - waitingBytes ||
                !waiting.TryAdd(order, data)) throw new InvalidDataException("Invalid command ordering or backlog");
            waitingBytes += size;
            return null;
        }

        public bool TryTakeNext(out byte[] data)
        {
            if (!waiting.Remove(incomingOrder + 1, out data)) return false;
            incomingOrder++;
            waitingBytes -= data.Length;
            gapSince = null;
            return true;
        }
    }
}
