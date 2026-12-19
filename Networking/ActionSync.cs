using Core.Events;
using Core.Localization;
using Core.Events.Logging;
using Game.Core.Blueprint;
using Game.Core.Coordinates;
using HarmonyLib;
using Shapez2Multiplayer.Packets;
using Shapez2Multiplayer.Networking;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Shapez2Multiplayer
{
    internal sealed class StaleEditException : Exception
    {
        public StaleEditException(string message) : base(message) { }
    }

    internal sealed class MapDivergenceException : Exception
    {
        public MapDivergenceException(string message) : base(message) { }
    }

    internal static class ActionSync
    {
        private sealed class History
        {
            public uint LastRequest, LastAccepted;
            public readonly List<IPlayerAction> Undo = new List<IPlayerAction>();
            public readonly List<IPlayerAction> Redo = new List<IPlayerAction>();
        }

        private static readonly Dictionary<uint, History> histories = new Dictionary<uint, History>();
        private static uint requested, completed;
        private static bool replaying;
        private static readonly SubmittedEdits submitted = new SubmittedEdits();
        private static readonly PredictionWindow predictions = new PredictionWindow(Predict, Revert);
        public static int ConfirmedBuildings => Shapez2Multiplayer.MapModel!.BuildingCount - predictions.Delta;

        // Only actions with an exact inverse and no economy effects are safe to
        // replay. Refuse an entire batch if any child needs host authority.
        internal static bool Measure(IPlayerAction action, ref int changes, ref int delta, bool forPrediction = true)
        {
            if (action is CombinedUndoablePlayerAction batch)
            {
                foreach (var child in batch.Actions)
                    if (!Measure(child, ref changes, ref delta, forPrediction)) return false;
                return true;
            }
            if (!(action is ActionModifyBuildings buildings)) return false;
            var data = buildings.Data;
            if (forPrediction && data.BlueprintCurrencyModification.TotalSub != 0) return false;
            changes += data.Place.Count + data.Delete.Count;
            delta += data.Place.Count - data.Delete.Count;
            if (forPrediction && changes > 64) return false;
            foreach (var placement in data.Place)
                if (placement.BuildingId.HasValue || placement.SerializedState != null || placement.ForceAllowPlace) return false;
            return true;
        }

        // Include all occupied cells, not just anchors, so a replacement beside
        // another player's multi-tile machine cannot bypass reconciliation.
        private static IEnumerable<GlobalTileCoordinate> Footprint(IPlayerAction action)
        {
            if (action is CombinedUndoablePlayerAction batch)
            {
                foreach (var child in batch.Actions)
                    foreach (var tile in Footprint(child)) yield return tile;
                yield break;
            }
            var map = Shapez2Multiplayer.MapModel!;
            var data = ((ActionModifyBuildings)action).Data;
            foreach (var deleted in data.Delete)
            {
                if (!map.TryGetBuilding(deleted.BuildingId, out var model))
                    throw new StaleEditException("Missing building in prediction");
                foreach (var tile in model.Tiles_G) yield return tile;
            }
            foreach (var placement in data.Place)
            {
                if (!map.TryGetIsland(placement.IslandId, out var island))
                    throw new StaleEditException("Missing island in prediction");
                foreach (var offset in placement.Definition.ConnectorData.Tiles)
                    yield return offset.To_I(placement.Transform_I).ToGlobal(island.Position);
            }
        }

        private static PredictionWindow.Applied? Predict(PlayerActionPacket request, IPlayerAction? action, int remaining)
        {
            action ??= request.Resolve();
            int changes = 0, delta = 0;
            if (!Measure(action, ref changes, ref delta) || changes == 0 || changes > remaining ||
                !action.IsPossible(Manager.InteractionMode)) return null;
            var map = Shapez2Multiplayer.MapModel!;
            int before = map.BuildingCount;
            var tiles = new HashSet<GlobalTileCoordinate>(Footprint(action));
            if (!Execute(action, out var inverse) || inverse == null || map.BuildingCount != before + delta)
                throw new MapDivergenceException("Incomplete predicted building edit");
            VerifyPlacements(action);
            return new PredictionWindow.Applied(action, inverse, changes, delta, tiles);
        }

        private static void Revert(PredictionWindow.Applied edit)
        {
            var map = Shapez2Multiplayer.MapModel!;
            int before = map.BuildingCount;
            if (!Execute(edit.Inverse, out _) || map.BuildingCount != before - edit.Delta)
                throw new MapDivergenceException("Cannot reverse local building edit");
            VerifyPlacements(edit.Inverse);
        }

        public static void ApplyConfiguration(Action change) => predictions.Reconcile(null, change);
        public static bool HasPending => completed != requested;
        internal static HashSet<GlobalTileCoordinate> PredictedTiles() => predictions.Occupied();
        internal static uint PendingEdits => requested - completed;
        internal static int Reconciliations { get; private set; }
        private static PlayerActionManager Manager => Shapez2Multiplayer.PlayerActions!;

        public static void Reset()
        {
            histories.Clear();
            predictions.Clear();
            submitted.Clear();
            requested = completed = 0;
            Reconciliations = 0;
            replaying = false;
        }

        public static void Forget(uint id) => histories.Remove(id);
        private static bool Research(IPlayerAction action) =>
            action is ResearchUpgradePlayerAction || action is LevelUpLinearUpgradePlayerAction;

        private static bool Request(PlayerActionPacket packet, IPlayerAction? local = null)
        {
            var client = MultiplayerCore.connectionManager!;
            if (!client.FinishedConnecting) return false;
            packet.Request = requested + 1;
            packet.Currency = 0; // Only the host stamps the pre-edit balance.
            if (packet.Kind != EditKind.Edit && HasPending) packet.AfterRequest = requested;
            submitted.Retain(packet);
            bool sent = false;
            try { sent = client.Send(packet); }
            finally
            {
                if (!sent) submitted.Complete(new PlayerActionPacket { Request = packet.Request });
            }
            if (!sent) return false;
            requested++;
            if (local != null)
            {
                try { predictions.Predict(packet, local); }
                catch (Exception ex)
                {
                    Shapez2Multiplayer.logger.Error?.Log($"Local prediction failed for {packet.Request}: {ex}");
                    client.RefreshRequested = true;
                }
            }
            return true;
        }

        private static void Publish(PlayerActionPacket packet, IConnection? author = null, PlayerActionPacket? request = null)
        {
            var map = Shapez2Multiplayer.MapModel!;
            packet.Buildings = map.BuildingCount;
            packet.Islands = map.IslandCount;
            var host = MultiplayerCore.socketManager!;
            host.FlushTime();
            var receipt = request == null ? null : packet.ReceiptFor(request);
            if (author != null && receipt != null)
            {
                host.SendTo(receipt, author);
                if (host.Connected.Count > 1) host.SendToAllExcept(packet, author);
            }
            else host.SendToAll(packet);
            // A snapshot taken here contains the post-edit counts and balances.
            host.FlushResearch();
        }

        // A selected island's inspector can read its buildings while the game is
        // deleting the island. Remove selections first, including children of batches.
        private static void DeselectDeleted(IPlayerAction action)
        {
            if (action is CombinedUndoablePlayerAction batch)
            {
                foreach (var child in batch.Actions) DeselectDeleted(child);
                return;
            }
            var state = Shapez2Multiplayer.GameSessionOrchestrator!.LocalPlayer.InteractionState;
            var client = MultiplayerCore.connectionManager;
            var host = MultiplayerCore.socketManager;

            void RemoveBuildings(Func<BuildingModel, bool> deleted)
            {
                var removed = state.BuildingSelection.Where(deleted).ToArray();
                if (removed.Length > 0) state.BuildingSelection.Remove(removed);
                client?.HostBuildingMassSelection?.RemoveDeleted(deleted);
                var previews = client?.PlayersBuildingMassSelections ?? host?.PlayersBuildingMassSelections;
                if (previews != null)
                    foreach (var preview in previews.Values) preview.RemoveDeleted(deleted);
            }

            if (host != null && action is ActionModifyBuildings edit)
            {
                var map = Shapez2Multiplayer.MapModel!;
                foreach (var payload in edit.Data.Place.Take(32))
                    if (map.TryGetIsland(payload.IslandId, out var island))
                        host.Factory.Prioritize(payload.Transform_I.ToGlobal(island).Position);
                foreach (var payload in edit.Data.Delete.Take(32))
                    if (map.TryGetBuilding(payload.BuildingId, out var removed))
                        host.Factory.Prioritize(removed.Tile_G);
            }
            if (action is ActionModifyBuildings buildings && buildings.Data.Delete.Count > 0)
            {
                var ids = buildings.Data.Delete.Select(d => d.BuildingId).ToHashSet();
                RemoveBuildings(b => ids.Contains(b.Id));
            }
            if (action is ActionModifyIsland islands && islands.Data.Delete.Count > 0)
            {
                var ids = islands.Data.Delete.Select(d => d.IslandId).ToHashSet();
                RemoveBuildings(b => ids.Contains(b.Island.Id));
                bool Deleted(IslandModel island) => ids.Contains(island.Id);
                var removed = state.IslandSelection.Where(Deleted).ToArray();
                if (removed.Length > 0) state.IslandSelection.Remove(removed);
                client?.HostIslandMassSelection?.RemoveDeleted(Deleted);
                var previews = client?.PlayersIslandMassSelections ?? host?.PlayersIslandMassSelections;
                if (previews != null)
                    foreach (var preview in previews.Values) preview.RemoveDeleted(Deleted);
            }
        }

        private static bool Execute(IPlayerAction action, out IPlayerAction reverse)
        {
            DeselectDeleted(action);
            replaying = true;
            try { return Manager.ExecuteActionImmediately_INTERNAL(action, out reverse); }
            finally { replaying = false; }
        }

        // Maintain independent undo histories. An undo request never supplies its
        // own inverse or deletes another player's most recent stack entry.
        private static void Record(List<IPlayerAction> undo, List<IPlayerAction> redo,
            EditKind kind, IPlayerAction action, IPlayerAction inverse)
        {
            if (kind == EditKind.Undo)
            {
                if (undo.Count > 0) undo.RemoveAt(undo.Count - 1);
                redo.Insert(0, inverse);
            }
            else if (kind == EditKind.Redo)
            {
                if (redo.Count > 0) redo.RemoveAt(0);
                undo.Add(inverse);
            }
            else if (action.Mode == PlayerActionMode.Undoable)
            {
                undo.Add(inverse);
                redo.Clear();
            }
            else if (action.Mode == PlayerActionMode.Blocking)
            {
                undo.Clear();
                redo.Clear();
            }
            if (undo.Count > 100) undo.RemoveAt(0);
        }

        public static void HandleRequest(IConnection peer, PlayerActionPacket request)
        {
            if (!histories.TryGetValue(peer.UniversalId, out var history))
                histories.Add(peer.UniversalId, history = new History());
            if (request.Origin != 0 || request.Request != history.LastRequest + 1 || request.Kind == EditKind.Rejected)
                throw new InvalidDataException("Unexpected edit request");
            history.LastRequest = request.Request;
            try
            {
                // An immediate undo following a rejected placement must never
                // remove the previous, unrelated building.
                if (!request.CanFollow(history.LastAccepted))
                    throw new StaleEditException("Previous edit was rejected");
                IPlayerAction action = request.Kind switch
                {
                    EditKind.Undo when history.Undo.Count > 0 => history.Undo[^1],
                    EditKind.Redo when history.Redo.Count > 0 => history.Redo[0],
                    EditKind.Edit => request.Resolve(),
                    _ => throw new StaleEditException("Empty history")
                };
                if (!action.IsPossible(Manager.InteractionMode)) throw new StaleEditException("Edit no longer possible");
                var commit = PlayerActionPacket.Capture(action, request.Kind);
                if (!Execute(action, out var inverse)) throw new StaleEditException("Game rejected the edit");
                Record(history.Undo, history.Redo, request.Kind, action, inverse);
                history.LastAccepted = request.Request;
                commit.Origin = peer.UniversalId;
                commit.Request = request.Request;
                if (Research(action))
                {
                    // Purchases are applied once on the host. Replicate the resulting balances.
                    commit.Body = Array.Empty<byte>();
                    MultiplayerEvents.MarkResearchDirty();
                }
                Publish(commit, peer, request);
            }
            catch (StaleEditException ex)
            {
                Shapez2Multiplayer.logger.Warning?.Log($"Rejected edit {peer.UniversalId}/{request.Request}: {ex.Message}");
                MultiplayerCore.socketManager!.SendTo(new PlayerActionPacket
                {
                    Kind = EditKind.Rejected, Origin = peer.UniversalId, Request = request.Request
                }, peer);
                MultiplayerEvents.MarkResearchDirty();
            }
        }

        // A replace can leave the total unchanged even when the game skipped a
        // placement. Check the actual anchors and orientation of the affected area.
        private static void VerifyPlacements(IPlayerAction action)
        {
            var map = Shapez2Multiplayer.MapModel!;
            void CheckBuilding(PlaceBuildingPayload payload, IslandModel parent)
            {
                var expected = payload.Transform_I.ToGlobal(parent);
                if (!map.TryGetBuilding(expected.Position, out var placed) ||
                    !placed.Tile_G.Equals(expected.Position) || !placed.Rotation_G.Equals(expected.Rotation) ||
                    !placed.Definition.Id.Equals(payload.Definition.Id))
                    throw new MapDivergenceException($"Building placement differs at {expected.Position}");
            }

            if (action is CombinedUndoablePlayerAction batch)
            {
                foreach (var child in batch.Actions) VerifyPlacements(child);
            }
            else if (action is ActionModifyBuildings buildings)
            {
                foreach (var payload in buildings.Data.Place)
                {
                    if (!map.TryGetIsland(payload.IslandId, out var parent))
                        throw new MapDivergenceException("Building parent missing after commit");
                    CheckBuilding(payload, parent);
                }
            }
            else if (action is ActionModifyIsland islands)
            {
                foreach (var payload in islands.Data.Place)
                {
                    if (!map.TryGetIsland(payload.Origin_GC, out var parent) ||
                        !parent.Position.Equals(payload.Origin_GC) || !parent.Rotation.Equals(payload.Rotation) ||
                        !parent.DefinitionId.Equals(payload.Definition.Id))
                        throw new MapDivergenceException($"Island placement differs at {payload.Origin_GC}");
                    foreach (var child in payload.PlaceBuildings) CheckBuilding(child, parent);
                }
            }
        }

        private static void CheckCounts(PlayerActionPacket commit)
        {
            var map = Shapez2Multiplayer.MapModel!;
            if (ConfirmedBuildings != commit.Buildings || map.IslandCount != commit.Islands)
                throw new MapDivergenceException($"Expected {commit.Islands}/{commit.Buildings}, got {map.IslandCount}/{ConfirmedBuildings}");
        }

        private static void RecordConfirmed(EditKind kind, IPlayerAction action, IPlayerAction inverse)
        {
            Record(Manager.UndoStack, Manager.RedoStack, kind, action, inverse);
            Manager._OnUndoRedoStackChanged.InvokeSafe(Manager.Logger);
        }

        private static void ExecuteCommit(PlayerActionPacket commit, IPlayerAction action, bool mine)
        {
            var currency = Shapez2Multiplayer.Research!.BlueprintCurrencyManager;
            if (currency.BlueprintCurrency.TotalSub != commit.Currency)
                currency.SetBlueprintCurrency(new BlueprintCurrency(commit.Currency));
            if (!Execute(action, out var inverse))
                throw new MapDivergenceException($"Cannot apply host {action.GetType().Name}");
            VerifyPlacements(action);
            CheckCounts(commit);
            if (mine) RecordConfirmed(commit.Kind, action, inverse);
        }

        // A disjoint blueprint may arrive after many local clicks. Keep those
        // edits in place instead of removing and rebuilding all of them at once.
        private static bool TryIndependent(PlayerActionPacket commit, bool mine)
        {
            if (!predictions.Active || commit.Kind != EditKind.Edit ||
                (mine && predictions.IsFirst(commit.Request))) return false;
            IPlayerAction action;
            try
            {
                action = commit.Resolve();
                int changes = 0, delta = 0;
                if (!Measure(action, ref changes, ref delta, forPrediction: false) ||
                    predictions.Overlaps(Footprint(action)) || !action.IsPossible(Manager.InteractionMode)) return false;
            }
            catch (StaleEditException) { return false; }
            ExecuteCommit(commit, action, mine);
            return true;
        }

        public static void ApplyCommit(PlayerActionPacket commit)
        {
            var client = MultiplayerCore.connectionManager!;
            bool mine = commit.Origin != 0 && commit.Origin == client.UniversalId;
            if (mine)
            {
                if (commit.Request != completed + 1 || completed == requested)
                    throw new InvalidDataException("Unexpected edit response");
                submitted.Complete(commit);
                completed++;
                var confirmed = predictions.Confirm(commit);
                if (confirmed != null)
                {
                    CheckCounts(commit);
                    RecordConfirmed(commit.Kind, confirmed.Action, confirmed.Inverse);
                    return;
                }
            }
            if (!mine && commit.ReuseBody) throw new InvalidDataException("Unexpected remote receipt");
            if (commit.Kind == EditKind.Rejected && !mine)
                throw new InvalidDataException("Rejection addressed to another player");
            if (commit.Kind != EditKind.Rejected && commit.Body.Length == 0)
            {
                CheckCounts(commit);
                return;
            }

            if (TryIndependent(commit, mine)) return;
            if (predictions.Active) Reconciliations++;
            predictions.Reconcile(mine ? (uint?)commit.Request : null, () =>
            {
                if (commit.Kind == EditKind.Rejected)
                {
                    Shapez2Multiplayer.logger.Warning?.Log($"Host rejected stale edit {commit.Request}");
                    Shapez2Multiplayer.HUD?.Events.ShowNotification.Invoke(
                        new HUDNotificationData(HUDNotificationType.Info, "multiplayer.edit-rejected".T()));
                    return;
                }
                ExecuteCommit(commit, commit.Resolve(), mine);
            });
        }

        [HarmonyPatch(typeof(PlayerActionManager), nameof(PlayerActionManager.ExecuteActionImmediately_INTERNAL))]
        private static class ExecutePatch
        {
            private static bool Prefix(PlayerActionManager __instance, IPlayerAction action, ref PlayerActionPacket? __state)
            {
                if (replaying || !MultiplayerCore.InLobby || __instance != Manager) return true;
                if (MultiplayerCore.socketManager?.Connecting.Count > 0) return false;
                if (MultiplayerCore.Client && !MultiplayerCore.connectionManager!.FinishedConnecting) return true;
                if (MultiplayerCore.Hosting && Research(action)) return true;
                try
                {
                    var packet = PlayerActionPacket.Capture(action, EditKind.Edit);
                    if (MultiplayerCore.Client)
                    {
                        Request(packet, action);
                        return false;
                    }
                    DeselectDeleted(action);
                    __state = packet;
                    return true;
                }
                catch (Exception ex)
                {
                    Shapez2Multiplayer.logger.Error?.Log($"Cannot replicate edit: {ex}");
                    return false;
                }
            }

            private static void Postfix(bool __result, PlayerActionPacket? __state)
            {
                if (__result && __state != null) Publish(__state);
            }
        }

        [HarmonyPatch(typeof(PlayerActionManager), nameof(PlayerActionManager.CanUndo))]
        private static class CanUndoPatch
        {
            private static bool Prefix(PlayerActionManager __instance, ref bool __result)
            {
                if (!MultiplayerCore.Client || __instance != Manager || !predictions.IsLatest(requested)) return true;
                __result = true;
                return false;
            }
        }

        [HarmonyPatch]
        private static class HistoryPatch
        {
            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(PlayerActionManager), "Undo");
                yield return AccessTools.Method(typeof(PlayerActionManager), "Redo");
            }

            private static bool Prefix(PlayerActionManager __instance, System.Reflection.MethodBase __originalMethod,
                ref (PlayerActionPacket packet, int count) __state)
            {
                if (!MultiplayerCore.InLobby || __instance != Manager) return true;
                bool undo = __originalMethod.Name == "Undo";
                var kind = undo ? EditKind.Undo : EditKind.Redo;
                var stack = undo ? __instance.UndoStack : __instance.RedoStack;
                if (MultiplayerCore.socketManager?.Connecting.Count > 0) return false;
                if (stack.Count == 0 && !(undo && predictions.IsLatest(requested))) return false;
                if (MultiplayerCore.Client)
                {
                    Request(new PlayerActionPacket { Kind = kind });
                    return false;
                }
                var action = undo ? stack[^1] : stack[0];
                if (!action.IsPossible(__instance.InteractionMode)) return false;
                try
                {
                    var packet = PlayerActionPacket.Capture(action, kind);
                    DeselectDeleted(action);
                    __state = (packet, stack.Count);
                    return true;
                }
                catch (Exception ex)
                {
                    Shapez2Multiplayer.logger.Error?.Log($"Cannot replicate {kind}: {ex}");
                    return false;
                }
            }

            private static void Postfix(PlayerActionManager __instance, (PlayerActionPacket packet, int count) __state)
            {
                if (__state.packet == null) return;
                var source = __state.packet.Kind == EditKind.Undo ? __instance.UndoStack : __instance.RedoStack;
                if (source.Count == __state.count - 1) Publish(__state.packet);
            }
        }
    }
}
