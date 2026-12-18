using Game.Content.AtomicBuildings.WireGlobalTransmitters.Receiver;
using Game.Content.Features.Signals;
using Game.Content.Features.Signals.Conductor;
using Game.Content.Features.Signals.Simulation;
using Game.Core.Serialization;
using Game.Core.Simulation;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Shapez2Multiplayer.Networking
{
    // Use the built-in serializers for processing timers, items, fluids and input
    // buffers. Only state classes with a known in-place restore contract belong here.
    internal sealed class MachineUnit : FactoryUnit
    {
        private static readonly HashSet<Type> supported = new HashSet<Type>
        {
            typeof(FullCutterSimulationState), typeof(HalfCutterSimulationState), typeof(PinPusherSimulationState),
            typeof(HalvesSwapperSimulationState), typeof(StackerSimulationState), typeof(RotatorSimulationState),
            typeof(ExtractorSimulationState), typeof(ItemProducerSimulationState), typeof(TrashSimulationState),
            typeof(SplitterSimulationState), typeof(PrioritySplitterSimulationState), typeof(MergerSimulationState),
            typeof(BeltReaderSimulationState), typeof(BeltFilterSimulationState), typeof(Lift1LayerSimulationState),
            typeof(Lift2LayerSimulationState), typeof(BeltPortReceiverDisabledState), typeof(BeltPortSenderBlockedState),
            typeof(BeltPortSenderDiscardState), typeof(BeltPortSenderTransferSimulationState), typeof(BeltPortSenderToHubSimulationState),
            typeof(PainterSimulationState), typeof(CrystalGeneratorSimulationState), typeof(MixerSimulationState),
            typeof(FluidStorageSimulationState), typeof(PipeGateSimulationState), typeof(FluidPortTransferState),
            typeof(FluidPortReceiverDisabledState), typeof(FluidPortSenderBlockedState), typeof(FluidPortSenderDiscardState),
            typeof(LogicGate2In1OutSimulationState), typeof(LogicGateCompareSimulationState), typeof(LogicGateIfSimulationState),
            typeof(LogicGateNotSimulationState), typeof(DisplaySimulationState), typeof(ControlledSignalReceiverState),
            typeof(ControlledSignalTransmitterState), typeof(SignalPortSenderBlockedState), typeof(SignalPortTransferState),
            typeof(Virtual1InSimulationState), typeof(Virtual2InSimulationState)
        };
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> bindings = new ConcurrentDictionary<Type, FieldInfo[]>();
        private readonly BuildingInstance building;
        private readonly ISimulationState? state;
        private readonly SignalConductorOutput[] outputs;

        public static MachineUnit? Create(IConnectableBuildingSimulation node)
        {
            var state = node.Building.State.As<ISimulationState>();
            if (state != null && !supported.Contains(state.GetType())) return null;
            var outputs = Array.Empty<SignalConductorOutput>();
            if (node.Simulation is ISignalSimulation signal && signal.NumSignalProviders > 0)
            {
                outputs = new SignalConductorOutput[signal.NumSignalProviders];
                for (int i = 0; i < outputs.Length; ++i)
                {
                    if (!(signal.GetSignalProvider(i) is SignalConductorOutput output)) return null;
                    outputs[i] = output;
                }
            }
            return state == null && outputs.Length == 0 ? null : new MachineUnit(node.Building, state, outputs);
        }

        internal MachineUnit(BuildingInstance building, ISimulationState? state, params SignalConductorOutput[] outputs)
            : base(new UnitKey(UnitKind.Machine, building.Transform.Position))
        {
            this.building = building;
            this.state = state;
            this.outputs = outputs;
        }

        protected override void Describe(BinaryWriter writer)
        {
            DescribeBuilding(writer, building);
            writer.Write(state?.GetType().Name ?? "");
            writer.Write(building.Configuration is ConstantSignalConfiguration);
            writer.Write(outputs.Length);
        }

        private static FieldInfo[] Bindings(Type type) => bindings.GetOrAdd(type, key =>
            key.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(BeltLaneState) || f.FieldType == typeof(BeltLaneState[]) ||
                    f.FieldType == typeof(SignalConductorInputState) || f.FieldType == typeof(FluidContainerState)).ToArray());

        private static ISimulationState Detached(Type type)
        {
            // Gate constructors bind conductors to their input state. Recreate
            // this link on a disposable state, never on a running gate.
            var copy = (ISimulationState)Activator.CreateInstance(type)!;
            foreach (var field in Bindings(type))
                if (field.GetValue(copy) is SignalConductorInputState input && input.InputConductor == null)
                    _ = new SignalConductorInput(input);
            return copy;
        }

        private static void Validate(ISimulationState live, ISimulationState incoming)
        {
            // The game's load path can allocate new lanes when counts change.
            // A live splitter/merger must keep every original lane reference.
            foreach (var field in Bindings(live.GetType()))
            {
                object? value = field.GetValue(incoming);
                if (value is BeltLaneState[] lanes)
                {
                    if (lanes.Length != ((BeltLaneState[])field.GetValue(live)!).Length)
                        throw new InvalidDataException("Machine lane count changed");
                    foreach (var item in lanes) ValidateLane(item);
                }
                if (value is BeltLaneState lane) ValidateLane(lane);
                if (value is FluidContainerState container && (container.Value.Units < 0 ||
                    (container.Value.Units > 0 && container.Fluid == null)))
                    throw new InvalidDataException("Invalid machine fluid amount");
            }
            if (incoming is BeltPortSenderTransferSimulationState port &&
                port.JumpLaneState.ItemCapacity != ((BeltPortSenderTransferSimulationState)live).JumpLaneState.ItemCapacity)
                throw new InvalidDataException("Transfer distance changed");
        }

        private static void ValidateLane(BeltLaneState lane)
        {
            if (lane.Progress_S < Steps.Zero || lane.Progress_S >= LaneConstants.ItemSpacing)
                throw new InvalidDataException("Machine item outside its lane");
        }

        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            if (state != null)
            {
                if (visitor.Writing) state.Sync(visitor);
                else if (commit)
                {
                    // BeltLaneState.Sync leaves old items in empty lanes.
                    foreach (var field in Bindings(state.GetType()))
                    {
                        object? value = field.GetValue(state);
                        if (value is BeltLaneState lane) lane.Clear();
                        if (value is BeltLaneState[] lanes) foreach (var item in lanes) item.Clear();
                    }
                    state.Sync(visitor);
                }
                else
                {
                    var copy = Detached(state.GetType());
                    copy.Sync(visitor);
                    Validate(state, copy);
                }
            }
            // Restoring just the output of a constant generator lasts one
            // logic tick. Its next update reads the live configuration again.
            if (building.Configuration is ConstantSignalConfiguration constant)
            {
                if (visitor.Writing) visitor.Serialize(constant.Value);
                else
                {
                    var value = visitor.Deserialize<ISignal>() ?? throw new InvalidDataException("Missing constant signal");
                    if (commit) constant.Value = value;
                }
            }
            foreach (var output in outputs)
            {
                if (visitor.Writing) visitor.Serialize(output.Last);
                else
                {
                    var signal = visitor.Deserialize<ISignal>() ?? throw new InvalidDataException("Missing signal output");
                    if (commit) output.Last = signal;
                }
            }
        }
    }
}
