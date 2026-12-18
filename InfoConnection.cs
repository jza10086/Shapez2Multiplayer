using System.IO;
using System.Text;

namespace Shapez2Multiplayer
{
    public class InfoConnection : IConnection
    {
        public InfoConnection()
        {
            
        }
        public InfoConnection(IConnection connection)
        {
            Id = connection.Id;
            UniversalId = connection.UniversalId;
            Name = connection.Name;
            Ping = connection.Ping;
            ProbeLoss = connection is InfoConnection info ? info.ProbeLoss : connection.Link.Metrics.Loss(Networking.PeerLink.Now);
        }

        public uint Id { get; private set; }
        public uint UniversalId { get; private set; }
        public string? Name { get; private set; }
        public int Ping { get; private set; }
        public int ProbeLoss { get; private set; } = -1;

        public Networking.PeerLink Link => throw new System.InvalidOperationException("This is a roster entry");
        public void Close()
        {
            
        }

        public bool Send(byte[] data, Packets.Packet packet)
        {
            return false;
        }
        public void Encode(Stream stream)
        {
            using BinaryWriter writer = new BinaryWriter(stream, UTF8Encoding.UTF8, true);
            writer.Write(Id);
            writer.Write(UniversalId);
            writer.Write(Name != null);
            if (Name != null) writer.Write(Name);
            writer.Write(Ping);
            writer.Write((short)ProbeLoss);
        }
        public static InfoConnection Decode(Stream stream)
        {
            var connection = new InfoConnection();
            connection.Update(stream);
            return connection;
        }
        public void Update(Stream stream)
        {
            using var reader = new BinaryReader(stream, UTF8Encoding.UTF8, true);
            Id = reader.ReadUInt32();
            UniversalId = reader.ReadUInt32();
            Name = reader.ReadBoolean() ? reader.ReadString() : null;
            Ping = reader.ReadInt32();
            ProbeLoss = reader.ReadInt16();
            if (ProbeLoss < -1 || ProbeLoss > 1000) throw new InvalidDataException("Invalid probe loss");
        }
        public void Update(InfoConnection infoConnection)
        {
            Id = infoConnection.Id;
            UniversalId = infoConnection.UniversalId;
            Name = infoConnection.Name;
            Ping = infoConnection.Ping;
            ProbeLoss = infoConnection.ProbeLoss;
        }

        public bool Equals(IConnection? other)
        {
            return other is InfoConnection connection && Equals(connection);
        }
        public bool Equals(InfoConnection? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return UniversalId == other.UniversalId;
        }
        public override bool Equals(object obj)
        {
            return obj is InfoConnection connection && Equals(connection);
        }
        public override int GetHashCode()
        {
            return (int)UniversalId;
        }
        public static bool operator ==(InfoConnection? left, InfoConnection? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null) return false;
            return left.Equals(right);
        }
        public static bool operator !=(InfoConnection? left, InfoConnection? right) => !(left == right);
    }
}
