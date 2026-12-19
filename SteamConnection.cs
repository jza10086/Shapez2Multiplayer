using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using Steamworks.Data;
using System.Collections.Generic;

namespace Shapez2Multiplayer
{
    public class SteamConnection : IConnection
    {
        public Connection Connection;
        public static readonly Dictionary<uint, string> NameCache = new Dictionary<uint, string>();

        public SteamConnection(Connection connection, bool host = false)
        {
            Connection = connection;
            Link = new PeerLink(Transmit, monitor: true);
            UniversalId = host ? 0 : MultiplayerCore.CurrentUniversalId++;
        }

        public uint Id { get => Connection.Id; set => Connection.Id = value; }
        public uint UniversalId { get; }
        public int Ping => Connection.QuickStatus().Ping;

        public string? Name => NameCache.GetValueOrDefault(Id, $"Player {UniversalId}");

        public void Close()
        {
            Connection.Close();
        }

        public PeerLink Link { get; }
        public bool Send(byte[] data, Packets.Packet type) => Link.EnqueuePacket(data, type);

        private bool Transmit(byte[] frame, bool reliable)
        {
            var flags = reliable ? SendType.Reliable : SendType.Unreliable;
            if (reliable && !Link.Stable && !PeerLink.IsBulk(frame) && frame.Length <= 1100)
                flags |= SendType.NoNagle;
            var result = Connection.SendMessage(frame, flags);
            if (result == Steamworks.Result.OK) return true;
            if (result != Steamworks.Result.LimitExceeded && reliable) Link.Fail($"Steam send failed: {result}");
            return false;
        }

        public static implicit operator Connection(SteamConnection connection) => connection.Connection;
        public bool Equals(IConnection? other)
        {
            return other is SteamConnection connection && Equals(connection);
        }
        public bool Equals(SteamConnection? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Connection == other.Connection;
        }
        public override bool Equals(object obj)
        {
            return obj is SteamConnection connection && Equals(connection);
        }
        public override int GetHashCode()
        {
            return Connection.GetHashCode();
        }
        public static bool operator ==(SteamConnection? left, SteamConnection? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null) return false;
            return left.Equals(right);
        }
        public static bool operator !=(SteamConnection? left, SteamConnection? right) => !(left == right);
    }
}
