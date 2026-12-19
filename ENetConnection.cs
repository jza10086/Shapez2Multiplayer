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
            Link = new PeerLink(Transmit, repeatSmallCommands: true, monitor: true, ping: () => Ping);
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
        public bool Send(byte[] data, Packets.Packet type) => Link.EnqueuePacket(data, type);

        private bool Transmit(byte[] frame, bool reliable)
        {
            var packet = new ENet.Packet();
            // A newer cursor should not cause ENet to discard a reordered probe.
            // LinkMetrics handles its own rolling window and late sequences.
            packet.Create(frame, reliable ? PacketFlags.Reliable :
                PeerLink.IsProbe(frame) ? PacketFlags.Unsequenced : PacketFlags.None);
            // Channel 0 carries input and commits, 1 probes, cursors and repeats, 2 blueprints and selection previews.
            byte channel = !reliable ? (byte)1 : PeerLink.IsBulk(frame) ? (byte)2 : (byte)0;
            if (Peer.Send(channel, ref packet)) return true;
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
