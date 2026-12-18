using Core.Events;
using Core.Localization;
using Game.Core.Research;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Shapez2Multiplayer.Packets
{
    public class SyncResearchManagerPacket : IPacket
    {
        public ResearchManager.SerializedData ResearchManagerSerializedData;
        private int buildings = -1, islands = -1;
        public SyncResearchManagerPacket() { }
        public SyncResearchManagerPacket(ResearchManager.SerializedData researchManagerSerializedData)
        {
            ResearchManagerSerializedData = researchManagerSerializedData;
        }
        public SyncResearchManagerPacket(ResearchManager researchManager)
        {
            ResearchManagerSerializedData = Encoding.SerializeResearchManager(researchManager);
            buildings = Shapez2Multiplayer.MapModel!.BuildingCount;
            islands = Shapez2Multiplayer.MapModel.IslandCount;
        }

        public void Decode(Stream stream)
        {
            using var reader = new BinaryReader(stream);
            buildings = reader.ReadInt32();
            islands = reader.ReadInt32();
            ResearchManagerSerializedData = Encoding.DecodeResearchManagerSerializedData(stream);
        }

        public bool Encode(Stream stream)
        {
            using var writer = new BinaryWriter(stream);
            writer.Write(buildings);
            writer.Write(islands);
            Encoding.Encode(ResearchManagerSerializedData, stream);
            return true;
        }
        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (connection != null)
            {
                Shapez2Multiplayer.logger.Warning.Log("Tried to handle SyncResearchManagerPacket on server");
                return;
            }
            var map = Shapez2Multiplayer.MapModel!;
            if (buildings != ActionSync.ConfirmedBuildings || islands != map.IslandCount)
                throw new MapDivergenceException($"Host snapshot differs: {buildings} buildings, {islands} islands");
            var researchManager = Shapez2Multiplayer.Research!;
            int levelTarget = ResearchManagerSerializedData.PlayerLevel.Level;
            if (levelTarget < 0 || levelTarget > 100000) throw new InvalidDataException("Invalid operator level");
            // Deliver new level rewards before reconciling balances, never after.
            while (researchManager.PlayerLevel.Level < levelTarget) researchManager.PlayerLevel.GrantPlayerLevel();
            if (researchManager.PlayerLevel.Level > levelTarget) researchManager.PlayerLevel.SetLevel(levelTarget);
            foreach (var id in ResearchManagerSerializedData.ResearchProgress.UnlockedUpgradeIds)
            {
                var upgradeId = new Game.Core.Research.ResearchUpgradeId(id);
                if (!researchManager.Progress.IsManuallyUnlocked(upgradeId))
                {
                    var upgrade = researchManager.Layout.GetUpgrade(upgradeId);
                    researchManager.UnlockManager._OnPlayerAboutToUnlockResearch.Invoke(upgrade);
                    if (researchManager.UnlockManager.TryUnlock(upgrade, true))
                        researchManager.UnlockManager._OnResearchManuallyUnlockedByPlayer.Invoke(upgrade);
                }
            }
            var storage = researchManager.ShapeStorage;
            var amounts = new Dictionary<UnifiedShapeId, ulong>();
            foreach (var kvp in ResearchManagerSerializedData.Shapes.StoredShapes)
            {
                if (kvp.Value < 0) throw new InvalidDataException("Negative shape amount");
                amounts.Add(new UnifiedShapeId(storage.ShapeIdManager.Resolve(kvp.Key)), (ulong)kvp.Value);
            }
            // Set balances without emitting delivery events and granting progress twice.
            foreach (var id in new List<UnifiedShapeId>(storage.StoredShapes.Keys))
                if (!amounts.ContainsKey(id) && storage.GetAmount(id) != 0) storage.Set(id, 0UL);
            foreach (var item in amounts)
                if (storage.GetAmount(item.Key) != item.Value) storage.Set(item.Key, item.Value);
            researchManager.BlueprintCurrencyManager.SetBlueprintCurrency(ResearchManagerSerializedData.BlueprintCurrency.BlueprintCurrency);
            researchManager.BlueprintCurrencyManager.TotalAmountSpent = ResearchManagerSerializedData.BlueprintCurrency.TotalAmountSpent;
            if (researchManager.PointStorage.Points.Amount != ResearchManagerSerializedData.PointCurrency.Points) researchManager.PointStorage.Set(new ResearchPointCurrency(ResearchManagerSerializedData.PointCurrency.Points));
            researchManager.PointStorage.TotalSpent = new ResearchPointCurrency(ResearchManagerSerializedData.PointCurrency.TotalSpent);
            foreach (var kvp in ResearchManagerSerializedData.LinearUpgrades.UpgradeLevels)
            {
                var linearUpgradeId = new ResearchLinearUpgradeId(kvp.Key);
                if (!researchManager.LinearUpgradeManager.Levels.TryGetValue(linearUpgradeId, out int level) || level != kvp.Value)
                {
                    researchManager.LinearUpgradeManager.SetLevel(linearUpgradeId, kvp.Value);
                }
            }
            var levels = researchManager.PlayerLevelGoals.Levels;
            var ResearchPlayerLevelGoalManagerOnLeveledUp = researchManager.PlayerLevelGoals._OnLeveledUp;
            var ResearchPlayerLevelGoalManagerOnChanged = researchManager.PlayerLevelGoals._OnChanged;
            foreach (var kvp in ResearchManagerSerializedData.PlayerLevelGoals.GoalLevels)
            {
                var levelGoalId = new PlayerLevelGoalId(kvp.Key);
                var currentLevel = researchManager.PlayerLevelGoals.GetLevel(levelGoalId);
                if (currentLevel < kvp.Value)
                {
                    levels[levelGoalId] = kvp.Value;
                    ResearchPlayerLevelGoalManagerOnLeveledUp.Invoke(levelGoalId, kvp.Value);
                    ResearchPlayerLevelGoalManagerOnChanged.Invoke();
                    Shapez2Multiplayer.GameSessionOrchestratorDependencyContainer.Resolve<IUISoundPlayer>().PlayResearchUnlocked();
                } else if (currentLevel > kvp.Value)
                {
                    levels[levelGoalId] = kvp.Value;
                    ResearchPlayerLevelGoalManagerOnChanged.Invoke();
                }
            }
        }
    }
}
