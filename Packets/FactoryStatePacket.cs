using Game.Core.Coordinates;
using Shapez2Multiplayer.Networking;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shapez2Multiplayer.Packets
{
    internal enum UnitKind : byte { Machine, Belt, Pipe, Wire, Channel }

    // No map-local object IDs. For networks, Direction distinguishes different
    // junctions on a crossing. For radio channels, Tile.x carries the channel ID.
    internal readonly struct UnitKey : IEquatable<UnitKey>
    {
        public readonly UnitKind Kind;
        public readonly GlobalTileCoordinate Tile;
        public readonly byte Direction;

        public UnitKey(UnitKind kind, GlobalTileCoordinate tile, byte direction = 0)
        {
            Kind = kind;
            Tile = tile;
            Direction = direction;
        }

        public bool Equals(UnitKey other) => Kind == other.Kind && Tile.Equals(other.Tile) && Direction == other.Direction;
        public override bool Equals(object? obj) => obj is UnitKey key && Equals(key);
        public override int GetHashCode() => HashCode.Combine(Kind, Tile, Direction);
        public override string ToString() => $"{Kind} {Tile}/{Direction}";
    }

    internal sealed class UnitSample
    {
        public readonly UnitKey Key;
        public readonly byte[] Layout;
        public readonly byte[] State;
        public int WireSize => 16 + Layout.Length + State.Length;

        public UnitSample(UnitKey key, byte[] layout, byte[] state)
        {
            Key = key;
            Layout = layout;
            State = state;
        }
    }

    public sealed class FactoryStatePacket : IPacket
    {
        internal const int Limit = 48 * 1024;
        internal const int MaxUnits = 384;
        internal long Time;
        internal readonly List<UnitSample> Samples = new List<UnitSample>();
        private const int HeaderSize = 10;
        private int size = HeaderSize;

        internal static bool FitsAlone(UnitSample sample) => sample.Layout.Length > 0 &&
            sample.State.Length > 0 && sample.WireSize <= Limit - HeaderSize;

        internal bool TryAdd(UnitSample sample)
        {
            if (Samples.Count >= MaxUnits || sample.WireSize > Limit - size || !FitsAlone(sample)) return false;
            Samples.Add(sample);
            size += sample.WireSize;
            return true;
        }

        public bool Encode(Stream stream)
        {
            if (Samples.Count == 0) return false;
            using var writer = new BinaryWriter(stream, UTF8Encoding.UTF8, true);
            writer.Write(Time);
            writer.Write((ushort)Samples.Count);
            foreach (var item in Samples)
            {
                writer.Write((byte)item.Key.Kind);
                Encoding.Encode(item.Key.Tile, stream);
                writer.Write(item.Key.Direction);
                writer.Write((ushort)item.Layout.Length);
                writer.Write((ushort)item.State.Length);
                writer.Write(item.Layout);
                writer.Write(item.State);
            }
            return true;
        }

        public void Decode(Stream stream)
        {
            if (stream.Length - stream.Position > Limit) throw new InvalidDataException("Factory checkpoint too large");
            using var reader = new BinaryReader(stream, UTF8Encoding.UTF8, true);
            Time = reader.ReadInt64();
            int count = reader.ReadUInt16();
            if (Time < 0 || count == 0 || count > MaxUnits) throw new InvalidDataException("Invalid checkpoint header");
            var seen = new HashSet<UnitKey>();
            for (int i = 0; i < count; ++i)
            {
                var kind = (UnitKind)reader.ReadByte();
                var key = new UnitKey(kind, Encoding.DecodeGlobalTileCoordinate(stream), reader.ReadByte());
                int layout = reader.ReadUInt16();
                int state = reader.ReadUInt16();
                bool network = kind == UnitKind.Pipe || kind == UnitKind.Wire;
                if (kind > UnitKind.Channel || key.Direction > (network ? 5 : 0) ||
                    !seen.Add(key) || layout == 0 || state == 0 || layout + state > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid checkpoint unit");
                if (!TryAdd(new UnitSample(key, reader.ReadBytes(layout), reader.ReadBytes(state))))
                    throw new InvalidDataException("Checkpoint exceeded budget");
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing checkpoint bytes");
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null || routedFrom != null || MultiplayerCore.connectionManager == null)
                throw new InvalidDataException("Only the host can send factory state");
            var client = MultiplayerCore.connectionManager;
            client.Factory.Apply(this, new FactoryWorld(Shapez2Multiplayer.GameSessionOrchestrator!), client.Clock.FinishedAt);
        }
    }
}
