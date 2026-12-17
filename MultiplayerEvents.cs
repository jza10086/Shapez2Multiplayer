using Game.Core.Research;
using Game.HUD.QuestArea.PinnedShapes;
using Game.Placement.Data;
using Shapez2Multiplayer.Packets;
using System;
using System.Linq;

namespace Shapez2Multiplayer
{
    public static class MultiplayerEvents
    {
        public static void OnPinAdded(IPin pin)
        {
            if (Shapez2Multiplayer.IgnorePinEvents) return;
            MultiplayerCore.SendToAll(new PinChangePacket(pin, false));
        }
        public static void OnPinRemoved(IPin pin)
        {
            if (Shapez2Multiplayer.IgnorePinEvents) return;
            MultiplayerCore.SendToAll(new PinChangePacket(pin, true));
        }
        public static void OnPlacementDataChanged(IPlacementData placementData, PlacementInputHolder placementInput)
        {
            if (!MultiplayerCore.InLobby) return;
            var packet = new PlacementIndicatorDataPacket(placementData, placementInput);
            if (MultiplayerCore.SendToAll(packet)) packet.MarkSent();
        }
        public static void MarkResearchDirty()
        {
            if (MultiplayerCore.socketManager != null) MultiplayerCore.socketManager.ResearchDirty = true;
        }
        public static void OnResearchLinearUpgradeManagerChanged(ResearchLinearUpgradeId researchLinearUpgradeId, int level)
        {
            MarkResearchDirty();
        }
        public static void OnResearchPlayerLevelManagerChanged()
        {
            MarkResearchDirty();
        }
        public static void OnResearchPlayerLevelGoalManagerChanged()
        {
            MarkResearchDirty();
        }
        public static void OnResearchUnlockProgressManagerChanged()
        {
            MarkResearchDirty();
        }
        public static void OnResearchUnlockManagerResearchManuallyUnlockedByPlayer(IResearchUpgrade upgrade)
        {
            MarkResearchDirty();
        }
        public static void OnPlayerInteractionStateChanged()
        {
            MultiplayerCore.SendToAll(new PlayerInteractionStateChangedPacket(Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.State));
        }
        public static void OnWaypointAdded(IPlayerWaypoint waypoint)
        {
            if (Shapez2Multiplayer.IgnoreWaypointEvents) return;
            MultiplayerCore.SendToAll(new UpdateWaypointPacket(waypoint));
        }
        public static void OnWaypointChanged(IPlayerWaypoint waypoint)
        {
            if (Shapez2Multiplayer.IgnoreWaypointEvents) return;
            MultiplayerCore.SendToAll(new UpdateWaypointPacket(waypoint));
        }
        public static void OnWaypointRemoved(IPlayerWaypoint waypoint)
        {
            if (Shapez2Multiplayer.IgnoreWaypointEvents) return;
            MultiplayerCore.SendToAll(new DeleteWaypointPacket(waypoint));
        }
    }
}
