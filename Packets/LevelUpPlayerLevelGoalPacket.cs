using Game.Core.Research;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    public class LevelUpPlayerLevelGoalPacket : IPacket
    {
        public PlayerLevelGoalId PlayerLevelGoalId;
        public int ExpectedLevel;
        public LevelUpPlayerLevelGoalPacket() { }
        public LevelUpPlayerLevelGoalPacket(PlayerLevelGoalId playerLevelGoalId, int expectedLevel)
        {
            PlayerLevelGoalId = playerLevelGoalId;
            ExpectedLevel = expectedLevel;
        }

        public void Decode(Stream stream)
        {
            using BinaryReader reader = new BinaryReader(stream);
            PlayerLevelGoalId = new PlayerLevelGoalId(reader.ReadString());
            ExpectedLevel = reader.ReadInt32();
        }

        public bool Encode(Stream stream)
        {
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(PlayerLevelGoalId.Id);
            writer.Write(ExpectedLevel);
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection == null) throw new InvalidDataException("Goal requests are host-only");
            var goals = Shapez2Multiplayer.Research!.PlayerLevelGoals;
            if (ExpectedLevel < 0 || !goals.TryGetLine(PlayerLevelGoalId, out _))
                throw new InvalidDataException("Invalid research goal");
            if (goals.GetLevel(PlayerLevelGoalId) == ExpectedLevel) goals.TryLevelUp(PlayerLevelGoalId);
            MultiplayerEvents.MarkResearchDirty();
        }
    }
}
