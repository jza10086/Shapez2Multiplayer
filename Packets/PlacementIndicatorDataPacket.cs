using Game.Placement.Data;
using System;
using Shapez2Multiplayer.Networking;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    public class PlacementIndicatorDataPacket : IPacket
    {
        public IPlacementData PlacementData;
        public PlacementInputHolder PlacementInputHolder;
        private bool clear;
        private byte[]? encoded;
        public PlacementIndicatorDataPacket() { }
        private static byte[]? lastPreview;
        public static bool SentToAllConnections = false;
        public PlacementIndicatorDataPacket(IPlacementData placementData, PlacementInputHolder placementInputHolder)
        {
            PlacementData = placementData;
            PlacementInputHolder = placementInputHolder;
        }

        public void Decode(Stream stream)
        {
            int flag = stream.ReadByte();
            if (flag == 0) { clear = true; return; }
            if (flag != 1) throw new InvalidDataException("Invalid placement preview");
            Encoding.serializationVisitor = new BinarySerializationVisitor(false, false, Savegame.CurrentVersion, stream, Shapez2Multiplayer.GameSessionOrchestrator.DataSerializers, Shapez2Multiplayer.logger);
            PlacementData = Encoding.DecodePlacementData(stream);
            PlacementInputHolder = Encoding.DecodePlacementInputHolder(stream);
        }

        public bool Encode(Stream stream)
        {
            // A large blueprint is sent in full only when it is committed. Clear
            // the previous ghost instead of filling the reliable queue with copies.
            using var preview = new MemoryStream();
            if (Encoding.PlacementInputHolderInputInfo.GetValue(PlacementInputHolder) != null)
            {
                Encoding.serializationVisitor = new BinarySerializationVisitor(true, false, Savegame.CurrentVersion,
                    preview, Shapez2Multiplayer.GameSessionOrchestrator!.DataSerializers, Shapez2Multiplayer.logger);
                Encoding.Encode(PlacementData, preview);
                if (preview.Length < PeerLink.Block) Encoding.Encode(PlacementInputHolder, preview);
            }
            encoded = preview.Length < PeerLink.Block ? preview.ToArray() : Array.Empty<byte>();
            if (SentToAllConnections && encoded.AsSpan().SequenceEqual(lastPreview)) return false;
            stream.WriteByte(encoded.Length == 0 ? (byte)0 : (byte)1);
            stream.Write(encoded);
            return true;
        }

        public void MarkSent()
        {
            if (encoded == null) return;
            lastPreview = encoded;
            SentToAllConnections = true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            var drawer = routedFrom != null ? MultiplayerCore.connectionManager.PlayersDrawers[routedFrom.UniversalId] : connection == null ? MultiplayerCore.connectionManager.HostDrawer : MultiplayerCore.socketManager.PlayersDrawers[connection.UniversalId];
            if (clear) { drawer.HasData = false; return; }
            drawer.OnPlacementDataChanged(PlacementData, PlacementInputHolder);
            drawer.HasData = Encoding.PlacementInputHolderInputInfo.GetValue(PlacementInputHolder) != null;
        }
    }
}
