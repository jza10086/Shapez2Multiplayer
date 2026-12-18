using Game.Content.Features.Fluids;
using Game.Content.Features.Signals;
using Game.Content.Features.Signals.Channels;
using Game.Content.Features.Signals.Conductor;
using Game.Core.Coordinates;
using Game.Core.Map.Simulation;
using Game.Core.Map.Simulation.Clustering;
using Game.Core.Serialization;
using Game.Core.Signals;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;
using System.IO;

namespace Shapez2Multiplayer.Networking
{
    // Network IDs, hash-set order and connector indexes are local to a map.
    // Sort world pivots so identical networks resolve to identical endpoints.
    internal readonly struct NetworkPort : IComparable<NetworkPort>
    {
        public readonly GlobalTilePivot Pivot;
        public readonly ITileSimulationConnector Connector;
        public readonly ISimulationConnector? Other;

        public NetworkPort(ITileSimulationConnector connector, ISimulationConnector? other)
        {
            Pivot = connector.Pivot;
            Connector = connector;
            Other = other;
        }

        public int CompareTo(NetworkPort other)
        {
            int n = Pivot.Position.x.CompareTo(other.Pivot.Position.x);
            if (n == 0) n = Pivot.Position.y.CompareTo(other.Pivot.Position.y);
            if (n == 0) n = Pivot.Position.z.CompareTo(other.Pivot.Position.z);
            if (n == 0) n = ((byte)Pivot.Direction.Value).CompareTo((byte)other.Pivot.Direction.Value);
            return n;
        }

        public static NetworkPort[]? Collect(ISimulationNode node)
        {
            var network = node.Simulation;
            if (network.NumConnectors == 0 || network.NumConnectors > 1024) return null;
            var ports = new NetworkPort[network.NumConnectors];
            for (int i = 0; i < ports.Length; ++i)
            {
                var other = node.Connectors[i];
                ports[i] = new NetworkPort((ITileSimulationConnector)network.GetConnector(i),
                    other.ConnectedNode == null ? null : other.ConnectedConnector);
            }
            Array.Sort(ports);
            return ports;
        }
    }

    internal abstract class NetworkUnit : FactoryUnit
    {
        protected readonly NetworkPort[] ports;
        private readonly int buildings;

        protected NetworkUnit(UnitKind kind, NetworkPort[] ports, int buildings)
            : base(new UnitKey(kind, ports[0].Pivot.Position, (byte)ports[0].Pivot.Direction.Value))
        {
            this.ports = ports;
            this.buildings = buildings;
        }

        public override bool Conflicts(HashSet<GlobalTileCoordinate> predicted)
        {
            if (predicted.Count > 0)
                foreach (var port in ports)
                    if (predicted.Contains(port.Pivot.Position) ||
                        predicted.Contains(port.Pivot.CounterpartConnector().Position)) return true;
            return false;
        }

        protected override void Describe(BinaryWriter writer)
        {
            writer.Write(buildings);
            writer.Write(ports.Length);
            foreach (var port in ports)
            {
                DescribePivot(writer, port.Pivot);
                writer.Write(port.Other?.GetType().Name ?? "");
            }
        }
    }

    internal sealed class WireUnit : NetworkUnit
    {
        private readonly SignalNetworkSimulation wire;

        public WireUnit(SignalNetworkSimulation wire, NetworkPort[] ports, int count) : base(UnitKind.Wire, ports, count)
        {
            this.wire = wire;
        }

        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            if (visitor.Writing) visitor.Serialize(wire.LastOutput);
            else
            {
                var merged = visitor.Deserialize<ISignal>() ?? throw new InvalidDataException("Missing wire value");
                if (commit) wire.LastOutput = merged;
            }
            foreach (var port in ports)
            {
                var connection = (SignalNetworkConnector)port.Connector;
                var input = (SignalConductorInput)connection.Receiver;
                var output = (SignalConductorOutput)connection.Provider;
                if (visitor.Writing || commit) input.Sync(visitor);
                else new SignalBuffer().Sync(visitor);
                if (visitor.Writing) visitor.Serialize(output.Last);
                else
                {
                    var value = visitor.Deserialize<ISignal>() ?? throw new InvalidDataException("Missing wire output");
                    if (commit) output.Last = value;
                }
            }
        }
    }

    internal sealed class ChannelUnit : FactoryUnit
    {
        private readonly SignalChannelRingBufferState state;

        public ChannelUnit(int id, SignalChannelRingBufferState state)
            : base(new UnitKey(UnitKind.Channel, new GlobalTileCoordinate(id, 0, 0))) => this.state = state;

        public override bool Conflicts(HashSet<GlobalTileCoordinate> predicted) => false;

        protected override void Describe(BinaryWriter writer) => writer.Write(state.TimedSignals.Length);

        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            if (visitor.Writing || commit) state.Sync(visitor);
            else new SignalChannelRingBufferState().Sync(visitor);
        }
    }

    internal sealed class PipeUnit : NetworkUnit
    {
        private readonly FluidNetworkSimulation pipe;

        public PipeUnit(FluidNetworkSimulation pipe, NetworkPort[] ports, int count) : base(UnitKind.Pipe, ports, count)
        {
            this.pipe = pipe;
        }

        // Pipes route fluid. The actual volumes live in endpoint containers.
        private static IFluidContainer? Endpoint(NetworkPort port) => port.Other switch
        {
            IFluidProviderConnector source => source.Provider as IFluidContainer,
            IFluidReceiverConnector sink => sink.Receiver as IFluidContainer,
            _ => null
        };

        private static FluidContainerState? Storage(IFluidContainer? container) => container switch
        {
            ProvidingFluidContainer source => source.State,
            ConsumingFluidContainer sink => sink.State,
            StoringFluidContainer storage => storage.State,
            _ => null
        };

        protected override void Describe(BinaryWriter writer)
        {
            base.Describe(writer);
            foreach (var port in ports)
            {
                var container = Endpoint(port);
                writer.Write(container?.GetType().Name ?? "");
                writer.Write(container?.Capacity.Units ?? -1);
            }
        }

        public override void Sync(ISerializationVisitor visitor, bool commit)
        {
            if (visitor.Writing)
            {
                visitor.Serialize(pipe.Fluid);
                visitor.WriteByte_1((byte)pipe.CurrentState);
                visitor.WriteFloat_4(pipe.ApproximatedNetworkSpeed);
            }
            else
            {
                var fluid = visitor.Deserialize<IFluid>();
                var state = (FluidNetworkSimulation.State)visitor.ReadByte_1();
                float speed = visitor.ReadFloat_4();
                if (state > FluidNetworkSimulation.State.Wasting || float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0)
                    throw new InvalidDataException("Invalid fluid flow");
                if (commit)
                {
                    pipe._Fluid = fluid;
                    pipe.CurrentState = state;
                    pipe.ApproximatedNetworkSpeed = speed;
                }
            }
            foreach (var port in ports)
            {
                var container = Endpoint(port);
                var state = Storage(container);
                if (state == null) continue;
                if (visitor.Writing) state.Sync(visitor);
                else
                {
                    var next = new FluidContainerState();
                    next.Sync(visitor);
                    if (next.Value.Units < 0 || next.Value > container!.Capacity ||
                        (next.Value.Units > 0 && next.Fluid == null))
                        throw new InvalidDataException("Fluid volume outside endpoint capacity");
                    if (!commit) continue;
                    state.Fluid = next.Fluid;
                    state.Value = next.Value;
                }
            }
        }
    }
}
