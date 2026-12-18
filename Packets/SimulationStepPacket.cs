using Game.Core.Simulation;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    // Advances between edits share the reliable stream with the edits themselves.
    public sealed class SimulationStepPacket : IPacket
    {
        public long TicksElapsed;
        // Exact simulation time for the occasional step at which all clusters
        // must finish together. Ordinary updates keep their camera-based LOD.
        public long Checkpoint = -1;

        public void Decode(Stream stream)
        {
            using var reader = new BinaryReader(stream);
            TicksElapsed = reader.ReadInt64();
            Checkpoint = reader.ReadInt64();
            if (Checkpoint < -1 || stream.Position != stream.Length ||
                TicksElapsed <= 0 || TicksElapsed > Ticks.TicksPerSecond)
                throw new InvalidDataException("Invalid simulation interval");
        }

        public bool Encode(Stream stream)
        {
            using var writer = new BinaryWriter(stream);
            writer.Write(TicksElapsed);
            writer.Write(Checkpoint);
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null) throw new InvalidDataException("Only a host can advance simulation");
            MultiplayerCore.connectionManager!.Clock.Advance(TicksElapsed, Checkpoint);
        }
    }
}
