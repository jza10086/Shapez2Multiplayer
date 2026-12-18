using System;
using System.Collections.Generic;
using System.IO;
using Game.Content.BuildingPath.Simulation;
using Game.Core.Coordinates;
using Game.Core.Serialization;
using Game.Core.Simulation;
using Shapez2Multiplayer.Packets;

namespace Shapez2Multiplayer.Networking
{
    // A conveyor path owns the ordering, but its slots are shared with each
    // tile's ConveyorSimulationState. Replacing the list would detach the tiles.
    internal sealed class ConveyorUnit : FactoryUnit
    {
        private readonly IReadOnlyList<BuildingInstance> buildings;
        private readonly BeltPathLaneState lane;

        public ConveyorUnit(ConnectableConveyorSimulation path)
            : this(path.Buildings, path.PathSimulation.Lane.State) { }

        internal ConveyorUnit(IReadOnlyList<BuildingInstance> buildings, BeltPathLaneState lane)
            : base(new UnitKey(UnitKind.Belt, buildings[0].Transform.Position))
        {
            this.buildings = buildings;
            this.lane = lane;
            if (buildings.Count > 2048 || lane.Slots.Count != buildings.Count * 2)
                throw new InvalidDataException("Unsupported conveyor path dimensions");
        }

        public override bool Conflicts(HashSet<GlobalTileCoordinate> predicted)
        {
            if (predicted.Count > 0)
                foreach (var building in buildings)
                    if (predicted.Contains(building.Transform.Position)) return true;
            return false;
        }

        protected override void Describe(BinaryWriter writer)
        {
            writer.Write((ushort)buildings.Count);
            foreach (var building in buildings) DescribeBuilding(writer, building);
        }

        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            foreach (var slot in lane.Slots)
            {
                if (visitor.Writing) { slot.Sync(visitor); continue; }
                // An empty slot in the game serializer leaves the destination
                // untouched. Decode into a clean slot, including explicit nulls.
                var next = new BeltSlotState();
                next.Sync(visitor);
                if (next.Progress_S < Steps.Zero || next.Progress_S >= LaneConstants.ItemSpacing)
                    throw new InvalidDataException("Conveyor position outside its slot");
                if (!commit) continue;
                slot.Item = next.Item;
                slot.Progress_S = next.Progress_S;
            }
            if (commit) lane.InvalidateIntegrity();
        }
    }
}
