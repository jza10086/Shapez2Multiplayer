using System;
using System.IO;
using System.Text;

namespace Shapez2Multiplayer.Packets
{
    public enum Packet : byte
    {
        Savegame,
        PlayerAction,
        Pause = 3,
        FinishedConnecting,
        PlayerInfo,
        DisconnectReason,
        UpdateConnectionInfo,
        SyncResearchManager,
        PinChange,
        PlacementIndicatorData,
        UniversalID,
        UpdateBuildingMassSelection,
        UpdateIslandMassSelection,
        Cursor = 16, // 14 and 15 belonged to protocol 1 chunk packets
        LevelUpPlayerLevelGoal,
        ViewportPropertyChanged,
        PlayerInteractionStateChanged,
        UpdateBuildingConfiguration,
        UpdateWaypoint,
        DeleteWaypoint,
        SimulationStep,
        FactoryState
    }
    public static class PacketExtensions
    {
        public static bool IsPreview(this Packet type) =>
            type == Packet.Cursor || type == Packet.ViewportPropertyChanged || type == Packet.PlacementIndicatorData ||
            type == Packet.UpdateBuildingMassSelection || type == Packet.UpdateIslandMassSelection ||
            type == Packet.PlayerInteractionStateChanged;

        public static bool MayRelay(this Packet type) => type.IsPreview() || type == Packet.PinChange ||
            type == Packet.UpdateWaypoint || type == Packet.DeleteWaypoint || type == Packet.UpdateBuildingConfiguration;

        public static byte[] WithOrigin(byte[] data, uint from)
        {
            if (data.Length < 2 || data[0] != 0) throw new InvalidDataException("Invalid relay source");
            var routed = new byte[data.Length + 4];
            routed[0] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(routed.AsSpan(1), from);
            Buffer.BlockCopy(data, 1, routed, 5, data.Length - 1);
            return routed;
        }

        public static Type GetType(this Packet packet) =>
            packet switch
            {
                Packet.SimulationStep => typeof(SimulationStepPacket),
                Packet.FactoryState => typeof(FactoryStatePacket),
                Packet.Savegame => typeof(SavegamePacket),
                Packet.PlayerAction => typeof(PlayerActionPacket),
                Packet.Pause => typeof(PausePacket),
                Packet.FinishedConnecting => typeof(FinishedConnectingPacket),
                Packet.PlayerInfo => typeof(PlayerInfoPacket),
                Packet.DisconnectReason => typeof(DisconnectReasonPacket),
                Packet.UpdateConnectionInfo => typeof(UpdateConnectionInfoPacket),
                Packet.SyncResearchManager => typeof(SyncResearchManagerPacket),
                Packet.PinChange => typeof(PinChangePacket),
                Packet.PlacementIndicatorData => typeof(PlacementIndicatorDataPacket),
                Packet.UniversalID => typeof(UniversalIDPacket),
                Packet.UpdateBuildingMassSelection => typeof(UpdateBuildingMassSelectionPacket),
                Packet.UpdateIslandMassSelection => typeof(UpdateIslandMassSelectionPacket),
                Packet.Cursor => typeof(CursorPacket),
                Packet.LevelUpPlayerLevelGoal => typeof(LevelUpPlayerLevelGoalPacket),
                Packet.ViewportPropertyChanged => typeof(ViewportPropertyChangedPacket),
                Packet.PlayerInteractionStateChanged => typeof(PlayerInteractionStateChangedPacket),
                Packet.UpdateBuildingConfiguration => typeof(UpdateBuildingConfigurationPacket),
                Packet.UpdateWaypoint => typeof(UpdateWaypointPacket),
                Packet.DeleteWaypoint => typeof(DeleteWaypointPacket),
                _ => throw new ArgumentException("Invalid packet"),
            };
        public static Packet GetFromType(Type type)
        {
            if (type == typeof(FactoryStatePacket)) return Packet.FactoryState;
            if (type == typeof(SimulationStepPacket)) return Packet.SimulationStep;
            if (type == typeof(SavegamePacket)) return Packet.Savegame;
            else if (type == typeof(PlayerActionPacket)) return Packet.PlayerAction;
            else if (type == typeof(PausePacket)) return Packet.Pause;
            else if (type == typeof(FinishedConnectingPacket)) return Packet.FinishedConnecting;
            else if (type == typeof(PlayerInfoPacket)) return Packet.PlayerInfo;
            else if (type == typeof(DisconnectReasonPacket)) return Packet.DisconnectReason;
            else if (type == typeof(UpdateConnectionInfoPacket)) return Packet.UpdateConnectionInfo;
            else if (type == typeof(SyncResearchManagerPacket)) return Packet.SyncResearchManager;
            else if (type == typeof(PinChangePacket)) return Packet.PinChange;
            else if (type == typeof(PlacementIndicatorDataPacket)) return Packet.PlacementIndicatorData;
            else if (type == typeof(UniversalIDPacket)) return Packet.UniversalID;
            else if (type == typeof(UpdateBuildingMassSelectionPacket)) return Packet.UpdateBuildingMassSelection;
            else if (type == typeof(UpdateIslandMassSelectionPacket)) return Packet.UpdateIslandMassSelection;
            else if (type == typeof(CursorPacket)) return Packet.Cursor;
            else if (type == typeof(LevelUpPlayerLevelGoalPacket)) return Packet.LevelUpPlayerLevelGoal;
            else if (type == typeof(ViewportPropertyChangedPacket)) return Packet.ViewportPropertyChanged;
            else if (type == typeof(PlayerInteractionStateChangedPacket)) return Packet.PlayerInteractionStateChanged;
            else if (type == typeof(UpdateBuildingConfigurationPacket)) return Packet.UpdateBuildingConfiguration;
            else if (type == typeof(UpdateWaypointPacket)) return Packet.UpdateWaypoint;
            else if (type == typeof(DeleteWaypointPacket)) return Packet.DeleteWaypoint;
            throw new ArgumentException("Invalid packet type");
        }
        public static byte[]? Encode(IPacket packet, uint? from = null)
        {
            using var stream = new MemoryStream();
            using BinaryWriter writer = new BinaryWriter(stream, UTF8Encoding.UTF8, true);
            writer.Write(from != null);
            if (from != null) writer.Write(from.Value);
            stream.WriteByte((byte)GetFromType(packet.GetType()));
            if (!packet.Encode(stream)) return null;
            return stream.ToArray();
        }
        public static IPacket Decode(byte[] data, out uint? from)
        {
            using var stream = new MemoryStream(data);
            using BinaryReader reader = new BinaryReader(stream, UTF8Encoding.UTF8, true);
            from = null;
            if (reader.ReadBoolean()) from = reader.ReadUInt32();
            var packet = GetPacket((Packet)reader.ReadByte());
            packet.Decode(stream);
            return packet;
        }
        public static IPacket Decode(byte[] data)
        {
            return Decode(data, out uint? _);
        }
        public static IPacket GetPacket(this Packet packet)
        {
#if DEBUG
            Shapez2Multiplayer.logger.Info?.Log($"Got packet of type {packet}");
#endif
            return packet switch
            {
                Packet.SimulationStep => new SimulationStepPacket(),
                Packet.FactoryState => new FactoryStatePacket(),
                Packet.Cursor => new CursorPacket(),
                Packet.PlayerAction => new PlayerActionPacket(),
                _ => (IPacket)Activator.CreateInstance(GetType(packet))
            };
        }
        public static Packet PacketFromData(byte[] data)
        {
            if (data.Length < 2 || data[0] > 1 || (data[0] == 1 && data.Length < 6))
                throw new InvalidDataException("Invalid packet prefix");
            return (Packet)data[data[0] == 0 ? 1 : 5];
        }
    }
}
