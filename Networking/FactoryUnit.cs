using System;
using System.Collections.Generic;
using System.IO;
using Game.Core.Coordinates;
using Game.Core.Serialization;
using Shapez2Multiplayer.Packets;

namespace Shapez2Multiplayer.Networking
{
    // One independently restorable piece of the live simulation. The layout is
    // computed from local objects. The sender never selects a CLR type to load.
    internal abstract class FactoryUnit
    {
        public readonly UnitKey Key;
        protected FactoryUnit(UnitKey key) => Key = key;
        protected abstract void Describe(BinaryWriter writer);
        public abstract void Sync(ISerializationVisitor visitor, bool commit);

        public byte[] Layout()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            Describe(writer);
            return stream.ToArray();
        }

        protected static void DescribeBuilding(BinaryWriter writer, BuildingInstance building)
        {
            Encoding.Encode(building.Transform.Position, writer.BaseStream);
            writer.Write((byte)building.Transform.Rotation.Value);
            writer.Write(building.Definition.Id.Name);
        }

        protected static void DescribePivot(BinaryWriter writer, GlobalTilePivot pivot)
        {
            Encoding.Encode(pivot.Position, writer.BaseStream);
            writer.Write((byte)pivot.Direction.Value);
        }

        public virtual bool Conflicts(HashSet<GlobalTileCoordinate> predicted) => predicted.Contains(Key.Tile);
    }

    internal enum RepairResult { Identical, Repaired, Skipped }

    internal sealed class FactoryCodec
    {
        private readonly IReadOnlyDictionary<Type, IDataSerializer> serializers;
        private readonly Core.Logging.ILogger logger;

        public FactoryCodec(IReadOnlyDictionary<Type, IDataSerializer> serializers, Core.Logging.ILogger logger)
        {
            this.serializers = serializers;
            this.logger = logger;
        }

        private BinarySerializationVisitor Visitor(Stream stream, bool write) =>
            new BinarySerializationVisitor(write, false, Game.Core.GameVersionEnvironment.CurrentVersion,
                stream, serializers, logger);

        private byte[] CaptureState(FactoryUnit unit)
        {
            using var stream = new MemoryStream();
            unit.Sync(Visitor(stream, true), false);
            return stream.ToArray();
        }

        public UnitSample Capture(FactoryUnit unit) => new UnitSample(unit.Key, unit.Layout(), CaptureState(unit));

        private void Read(FactoryUnit unit, byte[] bytes, bool commit)
        {
            using var stream = new MemoryStream(bytes, false);
            unit.Sync(Visitor(stream, false), commit);
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing simulation state");
        }

        // Dry-run the complete payload on detached state before touching the
        // live object graph. An unexpected game failure must restore the unit.
        public RepairResult Repair(FactoryUnit unit, UnitSample sample, HashSet<GlobalTileCoordinate> predicted)
        {
            if (!unit.Key.Equals(sample.Key) || unit.Conflicts(predicted) ||
                !unit.Layout().AsSpan().SequenceEqual(sample.Layout)) return RepairResult.Skipped;
            byte[] baseline = CaptureState(unit);
            if (baseline.AsSpan().SequenceEqual(sample.State)) return RepairResult.Identical;
            Read(unit, sample.State, false);
            try
            {
                Read(unit, sample.State, true);
                if (!CaptureState(unit).AsSpan().SequenceEqual(sample.State))
                    throw new InvalidDataException($"State did not round-trip for {unit.Key}");
                return RepairResult.Repaired;
            }
            catch (Exception failure)
            {
                try
                {
                    Read(unit, baseline, true);
                    if (!CaptureState(unit).AsSpan().SequenceEqual(baseline))
                        throw new InvalidDataException("Restored bytes differ");
                }
                catch (Exception rollback)
                {
                    throw new MapDivergenceException($"Failed to restore {unit.Key}: {failure.Message} / {rollback.Message}");
                }
                throw;
            }
        }
    }
}
