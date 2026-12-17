using ENet;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;

namespace Shapez2Multiplayer
{
    public class ENetConnection : IConnection, IEquatable<ENetConnection>
    {
        public Peer Peer;
        public static readonly Dictionary<uint, string> NameCache = new Dictionary<uint, string>();
        public ENetConnection(Peer peer, bool host = false)
        {
            Peer = peer;
            Link = new PeerLink(Transmit);
            UniversalId = host ? 0 : MultiplayerCore.CurrentUniversalId++;
        }

        public uint Id { get => Peer.ID; }
        public uint UniversalId { get; }
        public string? Name => NameCache.GetValueOrDefault(Id, $"Player {UniversalId}");
        public int Ping => (int)Peer.RoundTripTime;

        public void Close()
        {
            Peer.Disconnect(0);
        }

        public PeerLink Link { get; }
        public bool Send(byte[] data, Packets.Packet type) => Link.Enqueue(data, type == Packets.Packet.Cursor);

        private bool Transmit(byte[] frame, bool reliable)
        {
            var packet = new ENet.Packet();
            packet.Create(frame, reliable ? PacketFlags.Reliable : PacketFlags.None);
            if (Peer.Send((byte)(reliable ? 0 : 1), ref packet)) return true;
            packet.Dispose();
            return false;
        }

        public static implicit operator Peer(ENetConnection connection) => connection.Peer;

        public bool Equals(IConnection? other)
        {
            return other is ENetConnection connection && Equals(connection);
        }
        public bool Equals(ENetConnection? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Id == other.Id;
        }
        public override bool Equals(object obj)
        {
            return obj is ENetConnection connection && Equals(connection);
        }
        public override int GetHashCode()
        {
            return (int)Id;
        }
        public static bool operator ==(ENetConnection? left, ENetConnection? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null) return false;
            return left.Equals(right);
        }
        public static bool operator !=(ENetConnection? left, ENetConnection? right) => !(left == right);
    }
}
