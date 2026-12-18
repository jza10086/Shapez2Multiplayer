using Game.Core.Coordinates;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    // Only the constant-signal editor currently sends an out-of-band config change.
    public sealed class UpdateBuildingConfigurationPacket : IPacket
    {
        private GlobalTileCoordinate tile;
        private BuildingDefinitionId definition;
        private ConstantSignalConfiguration configuration = null!;

        public UpdateBuildingConfigurationPacket() { }
        public UpdateBuildingConfigurationPacket(BuildingModel building)
        {
            tile = building.Tile_G;
            definition = building.Definition.Id;
            configuration = (ConstantSignalConfiguration)building.Configuration;
        }

        public void Decode(Stream stream)
        {
            tile = Encoding.DecodeGlobalTileCoordinate(stream);
            definition = Encoding.DecodeBuildingDefinitionId(stream);
            configuration = new ConstantSignalConfiguration();
            configuration.Sync(new BinarySerializationVisitor(false, false, Savegame.CurrentVersion,
                stream, Shapez2Multiplayer.GameSessionOrchestrator!.DataSerializers, Shapez2Multiplayer.logger));
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing signal data");
        }

        public bool Encode(Stream stream)
        {
            Encoding.Encode(tile, stream);
            Encoding.Encode(definition, stream);
            configuration.Sync(new BinarySerializationVisitor(true, false, Savegame.CurrentVersion,
                stream, Shapez2Multiplayer.GameSessionOrchestrator!.DataSerializers, Shapez2Multiplayer.logger));
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (!Shapez2Multiplayer.MapModel!.TryGetBuilding(tile, out var building) ||
                !building.Tile_G.Equals(tile) || !building.Definition.Id.Equals(definition) ||
                !(building.Configuration is ConstantSignalConfiguration target))
                throw new StaleEditException($"Signal target changed at {tile}");
            target.Value = configuration.Value;
            MultiplayerCore.socketManager?.Factory.Prioritize(tile);
        }
    }
}
