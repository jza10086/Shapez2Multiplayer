using Game.Core.Simulation;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    // Advances between edits share the reliable stream with the edits themselves.
    public sealed class SimulationStepPacket : IPacket
    {
        public long TicksElapsed;

        public void Decode(Stream stream)
        {
            using var reader = new BinaryReader(stream);
            TicksElapsed = reader.ReadInt64();
            if (TicksElapsed <= 0 || TicksElapsed > Ticks.TicksPerSecond)
                throw new InvalidDataException("Invalid simulation interval");
        }

        public bool Encode(Stream stream)
        {
            using var writer = new BinaryWriter(stream);
            writer.Write(TicksElapsed);
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null) throw new InvalidDataException("Only a host can advance simulation");
            MultiplayerCore.connectionManager!.Clock.Add(TicksElapsed);
        }
    }
}
