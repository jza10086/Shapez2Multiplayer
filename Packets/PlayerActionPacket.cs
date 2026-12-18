using System;
using System.IO;
using System.Text;

namespace Shapez2Multiplayer.Packets
{
    public enum EditKind : byte { Edit, Undo, Redo, Rejected }

    // Requests have no origin. The host stamps the actual sender, captures the
    // pre-edit coordinates and only publishes a commit after successful execution.
    public sealed class PlayerActionPacket : IPacket
    {
        public EditKind Kind;
        public uint Origin;
        public uint Request;
        public uint AfterRequest;
        public bool ReuseBody;
        public int Buildings;
        public int Islands;
        public long Currency;
        public byte[] Body = Array.Empty<byte>();

        public static PlayerActionPacket Capture(IPlayerAction action, EditKind kind)
        {
            using var stream = new MemoryStream();
            Encoding.serializationVisitor = new BinarySerializationVisitor(true, false, Game.Core.GameVersionEnvironment.CurrentVersion,
                stream, Shapez2Multiplayer.GameSessionOrchestrator!.DataSerializers, Shapez2Multiplayer.logger);
            Encoding.Encode(action, stream);
            return new PlayerActionPacket
            {
                Kind = kind, Body = stream.ToArray(),
                Currency = Shapez2Multiplayer.Research!.BlueprintCurrencyManager.BlueprintCurrency.TotalSub
            };
        }

        internal bool CanFollow(uint lastAccepted) => AfterRequest == 0 || AfterRequest == lastAccepted;

        internal PlayerActionPacket? ReceiptFor(PlayerActionPacket request)
        {
            if (!request.ReuseBody || request.Kind != EditKind.Edit || Kind != EditKind.Edit ||
                Request != request.Request || Body.Length == 0 || !Body.AsSpan().SequenceEqual(request.Body)) return null;
            return new PlayerActionPacket
            {
                Origin = Origin, Request = Request, Kind = Kind, ReuseBody = true,
                Buildings = Buildings, Islands = Islands, Currency = Currency
            };
        }

        public IPlayerAction Resolve()
        {
            using var stream = new MemoryStream(Body, false);
            Encoding.serializationVisitor = new BinarySerializationVisitor(false, false, Game.Core.GameVersionEnvironment.CurrentVersion,
                stream, Shapez2Multiplayer.GameSessionOrchestrator!.DataSerializers, Shapez2Multiplayer.logger);
            var action = Encoding.DecodePlayerAction(stream);
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing player action data");
            return action;
        }

        public void Decode(Stream stream)
        {
            using var reader = new BinaryReader(stream, UTF8Encoding.UTF8, true);
            Kind = (EditKind)reader.ReadByte();
            if (Kind > EditKind.Rejected) throw new InvalidDataException("Invalid edit kind");
            Origin = reader.ReadUInt32();
            Request = reader.ReadUInt32();
            AfterRequest = reader.ReadUInt32();
            ReuseBody = reader.ReadBoolean();
            Buildings = reader.ReadInt32();
            Islands = reader.ReadInt32();
            Currency = reader.ReadInt64();
            Body = reader.ReadBytes(checked((int)(stream.Length - stream.Position)));
        }

        public bool Encode(Stream stream)
        {
            using var writer = new BinaryWriter(stream, UTF8Encoding.UTF8, true);
            writer.Write((byte)Kind);
            writer.Write(Origin);
            writer.Write(Request);
            writer.Write(AfterRequest);
            writer.Write(ReuseBody);
            writer.Write(Buildings);
            writer.Write(Islands);
            writer.Write(Currency);
            writer.Write(Body);
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null) ActionSync.HandleRequest(connection, this);
            else ActionSync.ApplyCommit(this);
        }
    }
}
