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
            long count = stream.Length - stream.Position;
            if (count != 4 && count != 8 && count != 16)
                throw new InvalidDataException("Invalid simulation step size");
            TicksElapsed = count == 4 ? reader.ReadUInt32() : reader.ReadInt64();
            Checkpoint = count == 16 ? reader.ReadInt64() : -1;
            if (Checkpoint < -1 || stream.Position != stream.Length ||
                TicksElapsed <= 0 || TicksElapsed > Ticks.TicksPerSecond)
                throw new InvalidDataException("Invalid simulation interval");
        }

        public bool Encode(Stream stream)
        {
            using var writer = new BinaryWriter(stream);
            if (TicksElapsed <= 0 || TicksElapsed > Ticks.TicksPerSecond || Checkpoint < -1)
                throw new InvalidDataException("Invalid simulation interval");
            if (Checkpoint == -1 && TicksElapsed <= uint.MaxValue) writer.Write((uint)TicksElapsed);
            else
            {
                writer.Write(TicksElapsed);
                if (Checkpoint >= 0) writer.Write(Checkpoint);
            }
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null) throw new InvalidDataException("Only a host can advance simulation");
            MultiplayerCore.connectionManager!.Clock.Advance(TicksElapsed, Checkpoint);
        }
    }
}
