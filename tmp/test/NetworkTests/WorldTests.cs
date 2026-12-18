using Core.Collections.Fixed;
using Game.Content.BuildingPath.Simulation;
using Game.Content.Features.Fluids;
using Game.Content.Features.Signals;
using Game.Content.Features.Signals.Channels;
using Game.Content.Features.Signals.Tick;
using Game.Core.Coordinates;
using Game.Core.Map.Simulation;
using Game.Core.Map.Simulation.Clustering;
using Game.Core.Simulation;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using System.Reflection;

internal static partial class Program
{
    // Match the simulator's read-only lookup surface. This avoids starting
    // Unity's profiler, rendering threads or a real save in the console tests.
    public class Lookups : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Call = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!, args!);
        public static T For<T>(Func<MethodInfo, object?[], object?> call) where T : class
        {
            var value = Create<T, Lookups>();
            ((Lookups)(object)value).Call = call;
            return value;
        }
    }

    sealed class TestWorld
    {
        public readonly FactorySync Sync = new();
        public readonly FactoryWorld World;
        public long Time;
        public readonly BeltPathLaneState Belt = new(8);
        public readonly FluidContainerState Tank = new();
        public readonly SignalNetworkSimulation Wire = new();
        public readonly SignalChannelRingBufferState Radio;
        public readonly LogicGateNotSimulation Gate;
        private readonly Dictionary<ILocalizedSimulation, ISimulationNode> index = new();
        private readonly Dictionary<GlobalTileCoordinate, ILocalizedTileSimulation> positions = new();
        private readonly List<ISimulationNode> nodes = new();
        private readonly ISimulationCluster cluster;
        private readonly SignalNetworkSystem wires = new(null!);
        private readonly FluidNetworkSimulationSystem pipes = new(null!);

        public TestWorld(FactoryCodec codec, int extras = 0, bool reverse = false)
        {
            cluster = Lookups.For<ISimulationCluster>((method, _) => method.Name switch
            {
                "get_ClusterTime" => new Ticks(Time),
                "get_SimulationsInUpdateOrder" => nodes,
                _ => throw new InvalidOperationException(method.Name)
            });
            var graph = Lookups.For<ISimulationGraph>((method, args) =>
            {
                switch (method.Name)
                {
                    case "get_Clusters": return new[] { cluster };
                    case "get_IsUpdating": return false;
                    case "get_SimulationTime": return new Ticks(Time);
                    case "TryGetNode":
                        bool found = index.TryGetValue((ILocalizedSimulation)args[0]!, out var node);
                        args[1] = node;
                        return found;
                    default: throw new InvalidOperationException(method.Name);
                }
            });
            var simulator = Lookups.For<ISimulator>((method, args) =>
            {
                if (method.Name == "TryGetSystem")
                {
                    args[0] = method.GetGenericArguments()[0] == typeof(SignalNetworkSystem) ? wires : pipes;
                    return true;
                }
                if (method.Name == "TryFindTileSimulation")
                {
                    bool found = positions.TryGetValue((GlobalTileCoordinate)args[0]!, out var simulation);
                    args[1] = simulation;
                    return found;
                }
                throw new InvalidOperationException(method.Name);
            });
            var registry = new SignalChannelRegistry(Array.Empty<(SignalChannelId, IReadOnlySignalChannel)>());
            Radio = ((SignalChannelRingBuffer)registry.GetOrCreateChannel(new SignalChannelId(73))).State;
            World = new FactoryWorld(graph, simulator, registry, codec);

            var tiles = Enumerable.Range(100, 4).Select(x => Building("belt", x)).ToList();
            var conveyor = new ConveyorPathSimulation(new ConveyorPathSimulationState { LaneState = Belt }, new BeltSpeed());
            Add(new ConnectableConveyorSimulation(tiles, conveyor), tiles[0].Transform.Position);
            var machine = Building("not", 22);
            Gate = new LogicGateNotSimulation(machine.State.New<LogicGateNotSimulationState>());
            Add(new ConnectableBuildingSimulation(machine, Gate), machine.Transform.Position);

            var pole = Building("wire", 32);
            var wire = new ConnectableSignalNetwork(Wire);
            var contacts = new[] { new GlobalTilePivot(pole.Transform.Position, TileDirection.South),
                new GlobalTilePivot(pole.Transform.Position, TileDirection.North) };
            if (reverse) Array.Reverse(contacts);
            wire.AddJunction(new SignalNetworkJunction(pole, FixedList64Bytes<GlobalTilePivot>.CreateFromList(contacts)));
            foreach (var pivot in contacts) Register(wires, pivot, wire);
            Add(wire, pole.Transform.Position);

            var pipe = new ConnectableFluidNetworkSimulation();
            var plumbing = Building("pipe", 71);
            var port = new GlobalTilePivot(plumbing.Transform.Position, TileDirection.East);
            pipe.AddBuilding(plumbing, new FluidNetworkJunction(port));
            Register(pipes, port, pipe);
            var tank = new StoringFluidContainer(Tank, new StoringFluidContainerConfiguration { Capacity = FluidUnit.FromLiters(500) });
            var endpoint = new FluidProviderConnector(tank, port.CounterpartConnector());
            var neighbor = new SimulationNode();
            neighbor.Init(Lookups.For<IConnectableSimulation>((method, _) => method.Name switch
            {
                "get_NumConnectors" => 1,
                "get_Simulation" => Gate,
                "GetConnector" => endpoint,
                _ => throw new InvalidOperationException(method.Name)
            }));
            Add(pipe, port.Position, new SimulationNodeConnector(neighbor, 0));
            for (int i = 0; i < extras; ++i)
            {
                var cell = Building("not", 500 + i);
                var state = cell.State.New<LogicGateNotSimulationState>();
                var gate = new LogicGateNotSimulation(state);
                gate.OutputConductor.Last = IntegerSignal.Get(i + 1);
                Add(new ConnectableBuildingSimulation(cell, gate), cell.Transform.Position);
            }
            if (reverse) nodes.Reverse();
        }

        static void Register<T>(object system, GlobalTilePivot pivot, T network)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = system.GetType();
            var field = type.GetField("NetworkByJunctionPivot", flags) ?? type.BaseType!.GetField("NetworkByJunctionPivot", flags)!;
            ((Dictionary<GlobalTilePivot, T>)field.GetValue(system)!).Add(pivot, network);
        }

        void Add(IConnectableTileSimulation simulation, GlobalTileCoordinate tile, params SimulationNodeConnector[] connectors)
        {
            if (connectors.Length == 0) connectors = new SimulationNodeConnector[simulation.NumConnectors];
            var node = Lookups.For<ISimulationNode>((method, _) => method.Name switch
            {
                "get_Cluster" => cluster,
                "get_Simulation" => simulation,
                "get_Connectors" => connectors,
                _ => throw new InvalidOperationException(method.Name)
            });
            nodes.Add(node);
            positions.Add(tile, simulation);
            index.Add(simulation, node);
        }

        public GlobalTileCoordinate AddLongPath(int length)
        {
            var tiles = Enumerable.Range(10000, length).Select(x => Building("basic-belt", x)).ToList();
            var state = new ConveyorPathSimulationState { LaneState = new BeltPathLaneState(2 * length) };
            var path = new ConnectableConveyorSimulation(tiles, new ConveyorPathSimulation(state, new BeltSpeed()));
            var first = tiles[0].Transform.Position;
            Add(path, first);
            return first;
        }

        public FactoryStatePacket Change(int sequence)
        {
            var value = IntegerSignal.Get(sequence);
            Gate.OutputConductor.Last = value;
            Wire.GetSignalReceiver(0).PushValue(value, Ticks.Zero, new SignalTicks(0));
            Radio.TimedSignals[2] = new SignalChannelRingBuffer.TimedSignal(value, new SignalTicks(sequence));
            Tank.Fluid = PaintAt(sequence % 2);
            Tank.Value = FluidUnit.FromLiters(sequence);
            foreach (var slot in Belt.Slots) slot.Clear();
            Belt.Slots[sequence % 8].Item = Item(1);
            Belt.Slots[sequence % 8].Progress_S = new Steps(sequence * 230);
            return Sync.Capture(World, Time);
        }

        public void Verify(int sequence)
        {
            Check(Tank.Fluid == PaintAt(sequence % 2) && Tank.Value == FluidUnit.FromLiters(sequence), "linked volume");
            Check(Gate.OutputConductor.Last.Equals(IntegerSignal.Get(sequence)), "wrong logic value");
            Check(Radio.TimedSignals[2].Tick.NumOfTicks == sequence, "wrong dynamic channel");
            Check(Belt.Slots.Count(slot => slot.HasItem) == 1 &&
                Belt.Slots[sequence % 8].Progress_S.Value == sequence * 230, "wrong belt placement");
        }
    }

    static void WorldTests(FactoryCodec codec)
    {
        var host = new TestWorld(codec);
        var client = new TestWorld(codec, reverse: true);
        for (int i = 1; i <= 20; ++i)
        {
            host.Time = client.Time = Ticks.TicksPerSecond * i;
            host.Sync.Prioritize(new GlobalTileCoordinate(100, 2, 0));
            var sample = host.Change(i);
            Check(sample.Samples.Count == 5 && sample.Samples.Select(s => s.Key.Kind).Distinct().Count() == 5,
                "duplicate or missing unit");
            var packet = (FactoryStatePacket)PacketExtensions.Decode(PacketExtensions.Encode(sample)!);
            client.Sync.Apply(packet, client.World, client.Time);
            client.Verify(i);
            var wire = client.Sync.Capture(client.World, client.Time).Samples.Single(s => s.Key.Kind == UnitKind.Wire);
            Check(wire.State.SequenceEqual(sample.Samples.Single(s => s.Key.Kind == UnitKind.Wire).State), "cross-map wire order");
        }
        Check(client.Sync.Repairs == 100 && client.Sync.Skipped == 0, "missing repairs or topology skips");
        host.Time += 1;
        var future = host.Change(21);
        client.Sync.Apply(future, client.World, client.Time);
        client.Verify(20);
        Check(client.Sync.Skipped == 5, "applied checkpoint at the wrong simulation time");
        var large = new TestWorld(codec, 900);
        var visited = new HashSet<UnitKey>();
        for (int i = 1; i <= 6; i++)
        {
            large.Time = i;
            var packet = large.Sync.Capture(large.World, i);
            Check(PacketExtensions.Encode(packet)!.Length <= FactoryStatePacket.Limit + 2, "oversized checkpoint");
            foreach (var item in packet.Samples) visited.Add(item.Key);
        }
        Check(visited.Count == 905, "rotating scan starved a simulation");
        Console.WriteLine("PASS 100 world repairs, cross-map ordering, time barrier and bounded rotation through 905 live units");

        // A 2046-tile test path fits the packet only if nothing else is sent.
        // Exercise both the recent-edit queue and the ordinary scan.
        var crowded = new TestWorld(codec);
        var position = crowded.AddLongPath(2046);
        crowded.Sync.Prioritize(position);
        var first = crowded.Sync.Capture(crowded.World, crowded.Time);
        Check(first.Samples.All(s => !s.Key.Tile.Equals(position)), "unexpectedly small path");
        crowded.Sync.Prioritize(position);
        var second = crowded.Sync.Capture(crowded.World, ++crowded.Time);
        Check(second.Samples.Single().Key.Tile.Equals(position) &&
            PacketExtensions.Encode(second)!.Length <= FactoryStatePacket.Limit + 2, "large unit starved by priority data");
        var oversized = new TestWorld(codec);
        oversized.AddLongPath(2048);
        for (int i = 0; i < 2; ++i)
            Check(oversized.Sync.Capture(oversized.World, ++oversized.Time).Samples.Count == 5, "oversized unit blocked rotation");
        Check(oversized.Sync.Skipped == 2, "oversized unit not counted");
        Console.WriteLine("PASS bounded scan retries a near-limit conveyor intact and skips an oversized path");
    }
}
