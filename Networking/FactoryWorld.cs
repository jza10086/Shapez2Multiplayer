using Game.Content.BuildingPath.Simulation;
using Game.Content.Features.Signals.Channels;
using Game.Core.Coordinates;
using Game.Core.Map.Simulation;
using Game.Core.Map.Simulation.Clustering;
using Shapez2Multiplayer.Packets;

namespace Shapez2Multiplayer.Networking
{
    // Resolve against the live graph only at the simulation boundary. A
    // connectable object or a graph node can be pooled and reused after edits.
    internal readonly struct FactoryWorld
    {
        public readonly ISimulationGraph Graph;
        public readonly ISimulator Simulator;
        public readonly SignalChannelRegistry Channels;
        public readonly FactoryCodec Codec;

        public FactoryWorld(GameSessionOrchestrator game) : this(game.MapSimulationGraph, game.Simulator,
            game.SignalChannelRegistry, new FactoryCodec(game.DataSerializers, Shapez2Multiplayer.logger)) { }

        internal FactoryWorld(ISimulationGraph graph, ISimulator simulator, SignalChannelRegistry channels, FactoryCodec codec)
        {
            Graph = graph;
            Simulator = simulator;
            Channels = channels;
            Codec = codec;
        }

        internal static FactoryUnit? FromNode(ISimulationNode node)
        {
            switch (node.Simulation)
            {
                case ConnectableConveyorSimulation path when path.Buildings.Count > 0:
                    return new ConveyorUnit(path);
                case IConnectableBuildingSimulation building:
                    return MachineUnit.Create(building);
                case ConnectableSignalNetwork wire:
                    var signals = NetworkPort.Collect(node);
                    return signals == null ? null : new WireUnit((SignalNetworkSimulation)wire.Simulation, signals, wire.Junctions.Count);
                case ConnectableFluidNetworkSimulation pipe:
                    var fluids = NetworkPort.Collect(node);
                    return fluids == null ? null : new PipeUnit((FluidNetworkSimulation)pipe.Simulation, fluids, pipe.Buildings.Count);
                default: return null;
            }
        }

        internal FactoryUnit? Locate(UnitKey key, long time)
        {
            if (key.Kind == UnitKind.Channel)
            {
                if (Channels.TryGetChannel(new SignalChannelId(key.Tile.x), out var channel) &&
                    channel is SignalChannelRingBuffer ring) return new ChannelUnit(key.Tile.x, ring.State);
                return null;
            }
            ILocalizedTileSimulation? simulation;
            var pivot = new GlobalTilePivot(key.Tile, new TileDirection((TileDirection.Serializable)key.Direction));
            if (key.Kind == UnitKind.Wire)
            {
                if (!Simulator.TryGetSystem<SignalNetworkSystem>(out var signals) ||
                    !signals.NetworkByJunctionPivot.TryGetValue(pivot, out var wire)) return null;
                simulation = wire;
            }
            else if (key.Kind == UnitKind.Pipe)
            {
                if (!Simulator.TryGetSystem<FluidNetworkSimulationSystem>(out var fluids) ||
                    !fluids.NetworkByJunctionPivot.TryGetValue(pivot, out var pipe)) return null;
                simulation = pipe;
            }
            else if (!Simulator.TryFindTileSimulation(key.Tile, out simulation)) return null;
            if (!Graph.TryGetNode(simulation, out var node) || node.Cluster.ClusterTime.Value != time) return null;
            return FromNode(node);
        }
    }
}
