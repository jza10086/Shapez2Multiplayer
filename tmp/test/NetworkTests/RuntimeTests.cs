using Game.Content.BuildingPath.Simulation;
using Game.Content.Features.Fluids;
using Game.Content.Features.Signals;
using Game.Content.Features.Signals.Channels;
using Game.Content.Features.Signals.Conductor;
using Game.Content.Features.Signals.Serialization;
using Game.Content.Features.Signals.Simulation;
using Game.Content.Features.Signals.Tick;
using Game.Core.Coordinates;
using Game.Core.Fluids;
using Game.Core.Serialization;
using Game.Core.Signals;
using Game.Core.Simulation;
using Shapez2Multiplayer;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using System.Reflection;

internal static partial class Program
{
    sealed class Paint(char code) : IShapeColor
    {
        public char Code => code;
    }

    sealed class Piece(char code) : IShapeSubPart
    {
        public char Code => code;
        public bool DestroyOnFallDown => false;
        public bool AllowColor => true;
        public bool AllowChangingColor => true;
    }

    sealed class Shapes
    {
        public readonly ShapeIdManager Ids = new();
        public readonly ShapeRegistry Registry;

        public Shapes()
        {
            var pieces = new[] { new Piece('C'), new Piece('R') };
            Registry = new ShapeRegistry(new FlexibleShapeDefinitionFactory(pieces, Paints, new ShapeHashParser(), Ids), Ids);
        }

        public ShapeItem Get(string code) => Registry.GetItem(Ids.Resolve(code));
    }

    static class FactoryFixture
    {
        public static readonly IShapeColor[] Colors = { new Paint('r'), new Paint('g') };
        public static readonly IBuildingConnectorData Connectors = DispatchProxy.Create<IBuildingConnectorData, EmptyGameProxy>();
    }

    static IShapeColor[] Paints => FactoryFixture.Colors;
    static ColorFluid PaintAt(int i) => ColorFluid.ForColor(Paints[i]);
    static FluidPackageItem Item(int liters) => new FluidPackageItem(PaintAt(0), FluidUnit.FromLiters(liters));

    // Real game states, simulation components and binary serializers. Only
    // building definitions, colors and the surrounding map are synthetic.
    static FactoryCodec RuntimeCodec(Shapes? shapes = null)
    {
        var ticks = new TicksSerializer();
        var fluid = new FluidSerializer(DispatchProxy.Create<IShapeColorScheme, EmptyGameProxy>());
        var units = new FluidUnitSerializer();
        shapes ??= new Shapes();
        var shape = new ShapeItemSerializer(shapes.Registry, shapes.Ids);
        var item = new BeltItemSerializer(shape, new FluidBlobItemSerializer(fluid, units));
        IDataSerializer[] serializers = { ticks, fluid, units, shape, item, new StepsSerializer(),
            new ShapeDefinitionSerializer(shapes.Registry, shapes.Ids), new ShapeCollapseResultSerializer(shapes.Ids),
            new SignalTickSerializer(ticks), new SignalSerializer(item, fluid) };
        return new FactoryCodec(serializers.ToDictionary(s => s.SerializedType), null!);
    }

    static BuildingInstance Building(string id, int x = 1)
    {
        var definition = new BuildingDefinition(new BuildingDefinitionId(id), FactoryFixture.Connectors);
        var transform = new GlobalTileTransform(new GlobalTileCoordinate(x, 2, 0), GridRotation.NoRotate);
        return new BuildingInstance(definition, transform, new SimulationStateContainer(), null);
    }

    static void RuntimeTests()
    {
        ProbeTests();
        var codec = RuntimeCodec();
        ConveyorTests(codec);
        ShapeTests();
        MachineTests(codec);
        MachineCoverage(codec);
        FluidTests(codec);
        FlowTests(codec);
        TransactionTests(codec);
        SignalTests(codec);
        CircuitTests(codec);
        CheckpointTests(codec);
        WorldTests(codec);
    }

    static void ProbeTests()
    {
        var metrics = new LinkMetrics();
        Check(metrics.Loss(0) == -1, "premature loss reading");
        for (uint i = 1; i <= 204; i++)
        {
            if (i == 9 || i == 150 || i == 10) continue;
            metrics.Observe(i, i * 100, i * 100 + 50, i);
            if (i == 12) metrics.Observe(10, 1000, 1252, 10);
        }
        Check(metrics.Loss(20450) == 10 && metrics.RemoteTicks == 204 && metrics.JitterMs == 0, "loss/reordering");
        metrics.Observe(205, 20500, 20630, 205);
        Check(metrics.JitterMs == 5 && metrics.Loss(22631) == -1, "jitter / stale loss");
        metrics.UpdateRates(0);
        metrics.Sent(1536);
        metrics.Received(4096);
        metrics.UpdateRates(1000);
        Check(metrics.SendBytesPerSecond == 1536 && metrics.ReceiveBytesPerSecond == 4096, "stream rates");
        metrics.SimulationTicks = 205 + Ticks.TicksPerSecond / 2;
        var summary = new NetworkSummary();
        summary.Add(177, metrics, 20630, true);
        Check(summary.Header("HOST", false).Contains("177 ms") && summary.Details(false, true).Contains("500 ms"),
            "HUD measures sim backlog independently of RTT");
        var fake = new FakePeer { Id = 91 };
        for (uint i = 1; i <= 204; i++)
            if (i != 30) fake.Link.Metrics.Observe(i, i, PeerLink.Now, 0);
        var roster = new UpdateConnectionInfoPacket(new() { new InfoConnection(fake) }, new());
        var decoded = (UpdateConnectionInfoPacket)PacketExtensions.Decode(PacketExtensions.Encode(roster)!);
        Check(decoded.UpdateConnections.Single().ProbeLoss == 5, "roster loss");
        Console.WriteLine("PASS network HUD loss, late arrivals, stale readings, jitter, rates, lag and roster");
    }

    static void ConveyorTests(FactoryCodec codec)
    {
        var buildings = new[] { Building("belt", 15), Building("belt", 16) };
        var a = new BeltPathLaneState(4);
        var b = new BeltPathLaneState(4);
        var host = new ConveyorUnit(buildings, a);
        var guest = new ConveyorUnit(buildings, b);
        a.Slots[0].Item = Item(1);
        a.Slots[0].Progress_S = new Steps(23456);
        a.Slots[2].Item = Item(2);
        b.Slots[1].Item = Item(3);
        b.Slots[1].Progress_S = new Steps(300);
        var oldSlot = b.Slots[1];
        var sample = codec.Capture(host);
        Check(codec.Repair(guest, sample, new() { buildings[1].Transform.Position }) == RepairResult.Skipped &&
            b.Slots[1].HasItem, "checkpoint crossed local prediction");
        Check(codec.Repair(guest, sample, new()) == RepairResult.Repaired, "conveyor repair");
        Check(b.Slots[0].Progress_S.Value == 23456 && !b.Slots[1].HasItem && b.Slots[1].Progress_S == Steps.Zero &&
            oldSlot == b.Slots[1] && ((FluidPackageItem)b.Slots[2].Item).Size == FluidUnit.FromLiters(2), "slot order and empty slots");
        Check(codec.Repair(guest, sample, new()) == RepairResult.Identical, "unnecessary second repair");
        var changed = new ConveyorUnit(new[] { buildings[0], Building("belt", 17) }, b);
        Check(codec.Repair(changed, sample, new()) == RepairResult.Skipped, "belt topology mismatch");
        var speed = new BeltSpeed { StepsPerTick = Steps.OneWorldUnit / Ticks.OneSecond };
        var first = new BeltPathLane(speed, a);
        var second = new BeltPathLane(speed, b);
        for (int i = 0; i < 10; ++i)
        {
            first.Update(Ticks.FromMilliSeconds(20));
            second.Update(Ticks.FromMilliSeconds(20));
        }
        Check(b.Slots[0].Progress_S.Value > 23456 && codec.Repair(guest, codec.Capture(host), new()) == RepairResult.Identical,
            "belts diverged after advancing");
        Console.WriteLine("PASS live conveyor items, spacing, empty slots, shared references and ten subsequent updates");
    }

    static void ShapeTests()
    {
        const string shapeCode = "Cr--Rg--:--Rr--Cg";
        var source = new Shapes();
        var target = new Shapes();
        var a = RuntimeCodec(source);
        var b = RuntimeCodec(target);
        var shape = source.Get(shapeCode);
        var other = target.Get("CgCgCgCg");
        var expected = target.Get(shapeCode);
        Check(shape.Definition.Id.Uid != expected.Definition.Id.Uid, "fixture needs different local shape IDs");
        var belt = new[] { Building("belt", 23) };
        var original = new BeltPathLaneState(2);
        var replica = new BeltPathLaneState(2);
        original.Slots[0].Item = shape;
        replica.Slots[0].Item = other;
        Check(b.Repair(new ConveyorUnit(belt, replica), a.Capture(new ConveyorUnit(belt, original)), new()) == RepairResult.Repaired &&
            replica.Slots[0].Item == expected, "shape was resolved by local ID");
        var server = new SignalChannelRingBufferState();
        var client = new SignalChannelRingBufferState();
        ISignal[] signals = { BeltItemSignal.From(shape), FluidSignal.From(PaintAt(1)), ConflictSignal.Instance, IntegerSignal.Get(29) };
        for (int i = 0; i < signals.Length; ++i)
            server.TimedSignals[i] = new SignalChannelRingBuffer.TimedSignal(signals[i], new SignalTicks(i + 1));
        Check(b.Repair(new ChannelUnit(7, client), a.Capture(new ChannelUnit(7, server)), new()) == RepairResult.Repaired &&
            ((BeltItemSignal)client.TimedSignals[0].Signal).Value == expected && ((FluidSignal)client.TimedSignals[1].Signal).Value == PaintAt(1) &&
            client.TimedSignals[2].Signal == ConflictSignal.Instance && client.TimedSignals[3].Signal.Equals(IntegerSignal.Get(29)), "typed wireless values");
        Console.WriteLine("PASS multi-layer shapes across different registries, shape, fluid, conflict and integer signals");
    }

    static void MachineTests(FactoryCodec codec)
    {
        var host = new RotatorSimulationState();
        var client = new RotatorSimulationState();
        host.ProcessingLaneState.Item = Item(1);
        host.ProcessingLaneState.Progress_S = new Steps(6751);
        client.InputLaneState.Item = Item(2);
        var processing = client.ProcessingLaneState;
        var target = new MachineUnit(Building("rotate"), client);
        var sample = codec.Capture(new MachineUnit(Building("rotate"), host));
        Check(codec.Repair(target, sample, new()) == RepairResult.Repaired && client.InputLaneState.Item == null &&
            processing == client.ProcessingLaneState && processing.Progress_S.Value == 6751, "processing lane restoration");
        host.ProcessingLaneState.Progress_S = LaneConstants.ItemSpacing;
        try { codec.Repair(target, codec.Capture(new MachineUnit(Building("rotate"), host)), new()); throw new Exception("invalid machine progress"); }
        catch (InvalidDataException) { }
        Check(processing.Progress_S.Value == 6751, "invalid position changed processing lane");
        var splitter = new SplitterSimulationState { OutputLaneStates = new[] { new BeltLaneState(), new BeltLaneState() } };
        var one = new SplitterSimulationState { OutputLaneStates = new[] { new BeltLaneState() } };
        var lanes = splitter.OutputLaneStates;
        try
        {
            codec.Repair(new MachineUnit(Building("split"), splitter), codec.Capture(new MachineUnit(Building("split"), one)), new());
            throw new Exception("incompatible splitter accepted");
        }
        catch (InvalidDataException) { }
        Check(lanes == splitter.OutputLaneStates && lanes.Length == 2, "splitter lanes detached");
        var mixer = new MixerSimulationState { MixingProgress_T = new Ticks(4702), MixingResult = PaintAt(0) };
        mixer.Chamber0ContainerState.Fluid = PaintAt(1);
        mixer.Chamber0ContainerState.Value = FluidUnit.FromLiters(5);
        var restored = new MixerSimulationState();
        Check(codec.Repair(new MachineUnit(Building("mix"), restored), codec.Capture(new MachineUnit(Building("mix"), mixer)),
            new()) == RepairResult.Repaired && restored.MixingProgress_T.Value == 4702 &&
            restored.Chamber0ContainerState.Value == FluidUnit.FromLiters(5), "mixer progress and chamber");
        Console.WriteLine("PASS machine progress, fluid chamber, stale inputs and mismatched splitter layout");
    }

    static void MachineCoverage(FactoryCodec codec)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var states = (HashSet<Type>)typeof(MachineUnit).GetField("supported", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        Check(states.Count > 30, "unexpected built-in machine list");
        foreach (var type in states)
        {
            ISimulationState Create()
            {
                var state = (ISimulationState)Activator.CreateInstance(type)!;
                foreach (var field in type.GetFields(members))
                    if (field.GetValue(state) is SignalConductorInputState signal) _ = new SignalConductorInput(signal);
                if (state is MergerSimulationState merger) merger.InputLaneStates = new[] { new BeltLaneState(), new BeltLaneState() };
                if (state is SplitterSimulationState splitter) splitter.OutputLaneStates = new[] { new BeltLaneState(), new BeltLaneState() };
                return state;
            }
            try
            {
                var host = Create();
                var guest = Create();
                foreach (var field in type.GetFields(members))
                {
                    if (field.GetValue(host) is BeltLaneState lane) lane.Item = Item(3);
                    if (field.GetValue(host) is BeltLaneState[] lanes) lanes[0].Item = Item(4);
                }
                // Merger input hooks select the inserted item before the next update.
                if (host is MergerSimulationState merger) merger.CurrentInputIndex = 0;
                var output = new SignalConductorOutput { Last = IntegerSignal.Get(7) };
                var sample = codec.Capture(new MachineUnit(Building("machine"), host, output));
                var target = new MachineUnit(Building("machine"), guest, new SignalConductorOutput());
                var held = type.GetFields(members)
                    .Where(f => f.GetValue(guest) is BeltLaneState or BeltLaneState[] or SignalConductorInputState or FluidContainerState)
                    .ToDictionary(f => f, f => f.GetValue(guest));
                Check(codec.Repair(target, sample, new()) == RepairResult.Repaired &&
                    codec.Repair(target, sample, new()) == RepairResult.Identical, "state failed to converge");
                foreach (var pair in held) Check(ReferenceEquals(pair.Value, pair.Key.GetValue(guest)), "detached field " + pair.Key.Name);
            }
            catch (Exception ex) { throw new Exception("Failed machine state " + type.Name, ex); }
        }
        Console.WriteLine($"PASS in-place serializer round-trip for all {states.Count} supported machine state classes");
    }

    static void FluidTests(FactoryCodec codec)
    {
        var pivot = new GlobalTilePivot(new GlobalTileCoordinate(-30, 5, 0), TileDirection.East);
        var config = new StoringFluidContainerConfiguration { Capacity = FluidUnit.FromLiters(100) };
        PipeUnit Make(FluidNetworkSimulation network, StoringFluidContainer storage)
        {
            var connector = new FluidNetworkConnector(network, pivot);
            var endpoint = new FluidProviderConnector(storage, pivot.CounterpartConnector());
            Check(connector.TryConnect(endpoint), "connect storage");
            return new PipeUnit(network, new[] { new NetworkPort(connector, endpoint) }, 1);
        }
        var a = new FluidNetworkSimulation();
        var b = new FluidNetworkSimulation();
        var container = new FluidContainerState { Fluid = PaintAt(1), Value = FluidUnit.FromLiters(23) };
        var tank = new StoringFluidContainer(new FluidContainerState { Fluid = PaintAt(0), Value = FluidUnit.FromLiters(8) }, config);
        var host = Make(a, new StoringFluidContainer(container, config));
        var target = Make(b, tank);
        var sample = codec.Capture(host);
        Check(codec.Repair(target, sample, new()) == RepairResult.Repaired && tank.Value == FluidUnit.FromLiters(23) &&
            tank.Fluid == PaintAt(1), "pipe endpoint identity");
        container.Value = FluidUnit.FromLiters(101);
        try { codec.Repair(target, codec.Capture(host), new()); throw new Exception("overfilled tank accepted"); }
        catch (InvalidDataException) { }
        Check(tank.Value == FluidUnit.FromLiters(23), "invalid tank damaged live volume");
        container.Clear();
        Check(codec.Repair(target, codec.Capture(host), new()) == RepairResult.Repaired &&
            tank.Value == FluidUnit.Zero && tank.Fluid == null, "empty pipe endpoint");
        Console.WriteLine("PASS pipe network and linked fluid tank, type, volume, overflow rejection and draining");
    }

    static void FlowTests(FactoryCodec codec)
    {
        (PipeUnit unit, FluidNetworkSimulation network, ProvidingFluidContainer source, ConsumingFluidContainer sink) Line(int paint)
        {
            var capacity = FluidUnit.FromLiters(100);
            var rate = FluidRate.FromLitersPerSecond(20);
            var supply = new ProvidingFluidContainer(new FluidContainerState { Fluid = PaintAt(paint), Value = capacity },
                new ProvidingFluidContainerConfiguration { Capacity = capacity, ProvidingRate = rate });
            var demand = new ConsumingFluidContainer(new FluidContainerState(),
                new ConsumingFluidContainerConfiguration { Capacity = capacity, ConsumingRate = rate });
            var network = new FluidNetworkSimulation();
            var inlet = new FluidNetworkConnector(network, new GlobalTilePivot(new GlobalTileCoordinate(10, -5, 0), TileDirection.West));
            var outlet = new FluidNetworkConnector(network, new GlobalTilePivot(new GlobalTileCoordinate(11, -5, 0), TileDirection.East));
            var provider = new FluidProviderConnector(supply, inlet.Pivot.CounterpartConnector());
            var receiver = new FluidReceiverConnector(demand, outlet.Pivot.CounterpartConnector());
            Check(inlet.TryConnect(provider) && outlet.TryConnect(receiver), "flow connection");
            return (new PipeUnit(network, new[] { new NetworkPort(inlet, provider), new NetworkPort(outlet, receiver) }, 2),
                network, supply, demand);
        }
        var a = Line(0);
        var b = Line(1);
        var dt = new Ticks(Ticks.TicksPerSecond / 10);
        a.network.Update(Ticks.Zero, dt);
        b.network.Update(Ticks.Zero, dt);
        a.network.Update(dt, dt);
        Check(a.sink.Value > FluidUnit.Zero && a.network.Fluid != b.network.Fluid, "missing initial flow");
        Check(codec.Repair(b.unit, codec.Capture(a.unit), new()) == RepairResult.Repaired &&
            a.sink.Value == b.sink.Value && a.source.Value == b.source.Value && a.network.Fluid == b.network.Fluid &&
            b.network.ApproximatedNetworkSpeed > 0, "flow did not recover");
        var before = b.sink.Value;
        for (int i = 2; i < 12; ++i)
        {
            var start = new Ticks(i * dt.Value);
            a.network.Update(start, dt);
            b.network.Update(start, dt);
            Check(a.sink.Value == b.sink.Value && b.sink.Fluid == PaintAt(0) &&
                a.source.Value == b.source.Value && b.sink.Value + b.source.Value == FluidUnit.FromLiters(100) &&
                a.network.CurrentState == b.network.CurrentState && a.network.ApproximatedNetworkSpeed == b.network.ApproximatedNetworkSpeed,
                "flow diverged after repair");
        }
        Check(b.sink.Value > before, "flow stopped after repair");
        Console.WriteLine("PASS active pipe flow, paint replacement, conservation and ten subsequent updates");
    }

    sealed class FaultUnit(byte value, int failures) : FactoryUnit(new UnitKey(UnitKind.Machine, default))
    {
        public byte Value = value;
        protected override void Describe(BinaryWriter writer) => writer.Write(1);
        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            if (visitor.Writing) { visitor.WriteByte_1(Value); return; }
            var next = visitor.ReadByte_1();
            if (!commit) return;
            Value = next;
            if (failures-- > 0) throw new IOException("injected write fault");
        }
    }

    static void TransactionTests(FactoryCodec codec)
    {
        var broken = new FaultUnit(17, 1);
        var sample = codec.Capture(new FaultUnit(19, 0));
        try { codec.Repair(broken, sample, new()); throw new Exception("suppressed failure"); }
        catch (IOException e) when (e.Message == "injected write fault") { }
        Check(broken.Value == 17, "mutation leaked after rollback");
        try { codec.Repair(new FaultUnit(17, 2), sample, new()); throw new Exception("suppressed rollback failure"); }
        catch (MapDivergenceException) { }
        Check(codec.Repair(broken, sample, new()) == RepairResult.Repaired && broken.Value == 19, "retry after rollback");
        Console.WriteLine("PASS transactional repair, fault after mutation and fatal rollback failure");
    }

    static void SignalTests(FactoryCodec codec)
    {
        var source = new LogicGateNotSimulationState();
        var replica = new LogicGateNotSimulationState();
        var a = new LogicGateNotSimulation(source);
        var b = new LogicGateNotSimulation(replica);
        a.InputConductor.PushValue(IntegerSignal.Get(7), Ticks.Zero, new SignalTicks(0));
        a.OutputConductor.Last = IntegerSignal.Get(3);
        var gate = new MachineUnit(Building("not"), source, a.OutputConductor);
        var target = new MachineUnit(Building("not"), replica, b.OutputConductor);
        Check(codec.Repair(target, codec.Capture(gate), new()) == RepairResult.Repaired &&
            b.InputConductor.GetMostRecent(true).Equals(IntegerSignal.Get(7)) &&
            b.OutputConductor.Last.Equals(IntegerSignal.Get(3)), "gate I/O");
        a.Update(Ticks.Zero, SignalSimulation.TicksPerSignal);
        b.Update(Ticks.Zero, SignalSimulation.TicksPerSignal);
        Check(b.OutputConductor.Last.Equals(IntegerSignal.Get(0)) &&
            codec.Repair(target, codec.Capture(gate), new()) == RepairResult.Identical, "post-repair NOT gate");
        var pivot = new GlobalTilePivot(new GlobalTileCoordinate(7, -4, 1), TileDirection.West);
        WireUnit Wire(SignalNetworkSimulation wire)
        {
            wire.AddConductor();
            var socket = new SignalNetworkConnector(wire.GetSignalReceiver(0), wire.GetSignalProvider(0), pivot);
            return new WireUnit(wire, new[] { new NetworkPort(socket, null) }, 4);
        }
        var left = new SignalNetworkSimulation();
        var right = new SignalNetworkSimulation();
        var original = Wire(left);
        var copy = Wire(right);
        left.GetSignalReceiver(0).PushValue(IntegerSignal.Get(9), Ticks.Zero, new SignalTicks(0));
        left.Update(Ticks.Zero, SignalSimulation.TicksPerSignal);
        Check(codec.Repair(copy, codec.Capture(original), new()) == RepairResult.Repaired &&
            right.LastOutput.Equals(IntegerSignal.Get(9)), "wire buffer");
        var server = new SignalChannelRingBufferState();
        var peer = new SignalChannelRingBufferState();
        server.TimedSignals[2] = new SignalChannelRingBuffer.TimedSignal(IntegerSignal.Get(98), new SignalTicks(122));
        Check(codec.Repair(new ChannelUnit(6, peer), codec.Capture(new ChannelUnit(6, server)), new()) == RepairResult.Repaired &&
            peer.TimedSignals[2].Tick.NumOfTicks == 122 && peer.TimedSignals[2].Signal.Equals(IntegerSignal.Get(98)), "dynamic channel");
        Console.WriteLine("PASS NOT gate, subsequent logic update, live wire buffer and timed wireless signal");
    }

    sealed class Circuit
    {
        public readonly ConstantSignalConfiguration Config = new();
        public readonly ConstantSignalSimulation Source;
        public readonly SignalNetworkSimulation Wire = new();
        public readonly LogicGateNotSimulation Inverter;
        public readonly FactoryUnit[] Units;

        public Circuit(int value)
        {
            Config.Value = IntegerSignal.Get(value);
            Source = new ConstantSignalSimulation(Config);
            var generator = Building("constant", 19);
            generator = new BuildingInstance(generator.Definition, generator.Transform, generator.State, Config);
            var invert = Building("not", 21);
            Inverter = new LogicGateNotSimulation(invert.State.New<LogicGateNotSimulationState>());
            Wire.AddConductor();
            Source.OutputConductor.Next = Wire.GetSignalReceiver(0);
            Wire.GetSignalProvider(0).Next = Inverter.InputConductor;
            var pivot = new GlobalTilePivot(new GlobalTileCoordinate(20, 2, 0), TileDirection.West);
            var port = new SignalNetworkConnector(Wire.GetSignalReceiver(0), Wire.GetSignalProvider(0), pivot);
            Units = new FactoryUnit[]
            {
                MachineUnit.Create(new ConnectableBuildingSimulation(generator, Source))!,
                new WireUnit(Wire, new[] { new NetworkPort(port, null) }, 1),
                MachineUnit.Create(new ConnectableBuildingSimulation(invert, Inverter))!
            };
        }

        public void Step(int tick)
        {
            var dt = SignalSimulation.TicksPerSignal;
            var start = new Ticks(tick * dt.Value);
            Source.Update(start, dt);
            Wire.Update(start, dt);
            Inverter.Update(start, dt);
        }
    }

    static void CircuitTests(FactoryCodec codec)
    {
        var host = new Circuit(0);
        var client = new Circuit(1);
        host.Step(0);
        client.Step(0);
        Check(!host.Inverter.OutputConductor.Last.Equals(client.Inverter.OutputConductor.Last), "fixture lacks signal conflict");
        for (int i = 0; i < host.Units.Length; ++i)
            Check(codec.Repair(client.Units[i], codec.Capture(host.Units[i]), new()) == RepairResult.Repaired, "circuit section " + i);
        for (int i = 1; i <= 20; ++i)
        {
            if (i == 9) host.Config.Value = client.Config.Value = IntegerSignal.Get(1);
            host.Step(i);
            client.Step(i);
            Check(client.Config.Value.Equals(host.Config.Value) && client.Wire.LastOutput.Equals(host.Wire.LastOutput) &&
                client.Inverter.OutputConductor.Last.Equals(host.Inverter.OutputConductor.Last), "diverged circuit at " + i);
        }
        Check(client.Wire.LastOutput.Equals(IntegerSignal.Get(1)), "wire stopped after repair");
        Console.WriteLine("PASS constant source, linked wire and NOT gate after twenty ticks and a configuration change");
    }

    static void CheckpointTests(FactoryCodec codec)
    {
        var clock = new SimulationClock();
        clock.Finished(900);
        clock.Advance(100, -1);
        clock.Advance(100, 1100);
        Check(clock.Take(75) == 75 && clock.BoundaryPending, "premature checkpoint");
        try { clock.Advance(1, -1); throw new Exception("crossed factory boundary"); }
        catch (InvalidOperationException) { }
        Check(clock.Take(1000) == 125 && !clock.BoundaryPending, "boundary time");
        var packet = new FactoryStatePacket { Time = 1100 };
        var sample = codec.Capture(new MachineUnit(Building("rotate"), new RotatorSimulationState()));
        Check(packet.TryAdd(sample), "append sample");
        var data = PacketExtensions.Encode(packet)!;
        var decoded = (FactoryStatePacket)PacketExtensions.Decode(data);
        Check(decoded.Time == 1100 && decoded.Samples.Single().Key.Equals(sample.Key), "factory framing");
        try { PacketExtensions.Decode(data[..^1]); throw new Exception("truncated sample"); }
        catch (InvalidDataException) { }
        try { decoded.Handle(new FakePeer()); throw new Exception("client supplied state"); }
        catch (InvalidDataException) { }
        var live = new RotatorSimulationState();
        live.InputLaneState.Item = Item(2);
        var node = new MachineUnit(Building("rotate"), live);
        try { codec.Repair(node, new UnitSample(sample.Key, sample.Layout, sample.State[..^1]), new()); throw new Exception("partial restore"); }
        catch (EndOfStreamException) { }
        Check(live.InputLaneState.Item != null, "truncated simulation damaged machine");
        Console.WriteLine("PASS simulation boundary, host authority, factory wire format and dry-run rejection");
    }
}
