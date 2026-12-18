using Core.Localization;
using System.IO;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;
using UnityEngine;
using Shapez2Multiplayer.Networking;

namespace Shapez2Multiplayer
{
    public class ShapezSocketManager
    {
        private List<ISocketManager> _socketManagers = new List<ISocketManager>();
        public IReadOnlyCollection<ISocketManager> SocketManagers => _socketManagers;
        private IEnumerable<IConnection> Peers => _socketManagers.SelectMany(s => s.Connected);
        public IReadOnlyCollection<IConnection> Connected => Peers.Where(c => c.Link.Ready && c.Link.Failure == null).ToArray();
        public readonly List<IConnection> Connecting = new List<IConnection>();
        private readonly Queue<(IConnection peer, byte[] bytes)> deferred = new Queue<(IConnection, byte[])>();
        private int deferredBytes;
        private readonly Dictionary<uint, long> loadingSince = new Dictionary<uint, long>();
        public bool ResearchDirty = true;
        public readonly SimulationClock Clock = new SimulationClock();
        internal readonly FactorySync Factory = new FactorySync();
        public void FlushTime(long checkpoint = -1)
        {
            if (Clock.Pending > 0) SendToAll(new SimulationStepPacket { TicksElapsed = Clock.Take(long.MaxValue), Checkpoint = checkpoint });
        }

        public void FlushResearch()
        {
            if (!ResearchDirty || Connecting.Count > 0 || Connected.Count == 0) return;
            ResearchDirty = false;
            SyncResearchTimer = 0;
            FlushTime();
            SendToAll(new SyncResearchManagerPacket(Shapez2Multiplayer.Research!));
        }

        public Dictionary<uint, OtherPlayerEntityPlacementDrawer> PlayersDrawers = new Dictionary<uint, OtherPlayerEntityPlacementDrawer>();
        public Dictionary<uint, OtherPlayerHUDBuildingMassSelection> PlayersBuildingMassSelections = new Dictionary<uint, OtherPlayerHUDBuildingMassSelection>();
        public Dictionary<uint, OtherPlayerHUDIslandMassSelection> PlayersIslandMassSelections = new Dictionary<uint, OtherPlayerHUDIslandMassSelection>();
        public ShapezSocketManager(ISocketManager socketManager)
        {
            socketManager.DisconnectedEvent += OnDisconnected;
            socketManager.MessageEvent += OnMessage;
            lock (_socketManagers)
            {
                _socketManagers.Add(socketManager);
            }
        }
        public void AddSocketManager(ISocketManager socketManager)
        {
            socketManager.DisconnectedEvent += OnDisconnected;
            socketManager.MessageEvent += OnMessage;
            lock (_socketManagers)
            {
                _socketManagers.Add(socketManager);
            }
        }
        public void RemoveSocketManager(ISocketManager socketManager)
        {
            socketManager.Close();
            lock (_socketManagers)
            {
                _socketManagers.Remove(socketManager);
            }
        }
        public void OnConnected(IConnection connection)
        {
            Connecting.Add(connection);
            FlushTime();
            Shapez2Multiplayer.logger.Info?.Log("Client connected: " + connection.UniversalId);
            HUDMultiplayerPausePanel.instance.AddPlayer(connection);
            PlayersDrawers.Add(connection.UniversalId, Shapez2Multiplayer.CreateOtherPlayerEntityPlacementDrawer());
            PlayersBuildingMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDBuildingMassSelection(connection));
            PlayersIslandMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDIslandMassSelection(connection));
            if (!connection.Send(PacketExtensions.Encode(new UniversalIDPacket(connection.UniversalId)), Packets.Packet.UniversalID)) Shapez2Multiplayer.logger.Warning.Log($"Failed to send UniversalId Packet");
            SendToAll(new UpdateConnectionInfoPacket(Connected.Select(c => new InfoConnection(c)).ToList(), new List<uint>()));
            if (Connecting.Count >= 1)
            {
                SendToAllExcept(new PausePacket(true, new CombinedText("multiplayer.paused-dialog.description-waitingforplayer".T(), new RawText("\n"+string.Join(", ", Connecting.Select(c => c.Name))))), Connecting);
                new PausePacket(true, new CombinedText("multiplayer.paused-dialog.description-waitingforplayer".T(), new RawText("\n" + string.Join(", ", Connecting.Select(c => c.Name))))).Handle(null);
            }
            Shapez2Multiplayer.YetToRecieveSavegame.Add(connection);
            if (Shapez2Multiplayer.YetToRecieveSavegame.Count == 1 && !Shapez2Multiplayer.GameSessionOrchestrator!.TrySaveCurrentAsync())
                connection.Link.Fail("Could not create the initial host snapshot");
        }

        public void OnDisconnected(IConnection connection)
        {
            Shapez2Multiplayer.logger.Info?.Log("Client disconnected: " + connection.UniversalId);
            if (connection is ENetConnection) ENetConnection.NameCache.Remove(connection.Id);
            if (connection is SteamConnection) SteamConnection.NameCache.Remove(connection.Id);
            if (!PlayersDrawers.ContainsKey(connection.UniversalId)) return;
            Shapez2Multiplayer.YetToRecieveSavegame.Remove(connection);
            loadingSince.Remove(connection.UniversalId);
            HUDMultiplayerPausePanel.instance.RemovePlayer(connection);
            ActionSync.Forget(connection.UniversalId);
            if (!Connected.Any(other => other != connection)) Clock.Take(long.MaxValue);
            PlayersDrawers.Remove(connection.UniversalId);
            PlayersBuildingMassSelections.Remove(connection.UniversalId);
            PlayersIslandMassSelections.Remove(connection.UniversalId);
            HUDMultiplayerCursors.Instance.RemoveCursor(connection);
            SendToAll(new UpdateConnectionInfoPacket(new List<InfoConnection>(), new List<uint>() { connection.UniversalId }));
            if (Connecting.Remove(connection) && Connecting.Count == 0)
            {
                SendToAllExcept(new PausePacket(false), connection);
                new PausePacket(false).Handle(null);
            }
            Shapez2Multiplayer.HUD.Events.ShowNotification.Invoke(new HUDNotificationData(HUDNotificationType.Info, "multiplayer.player-lost-connection".T().Bind("player-name", new RawText(connection.Name))));
        }
        public void Disconnect(IConnection connection, MultiplayerCore.DisconnectReason? reason = null)
        {
            if (reason.HasValue)
            {
                SendTo(new DisconnectReasonPacket(reason.Value), connection);
                connection.Link.Pump(PeerLink.Now);
            }
            connection.Close();
        }

        public void PumpLinks()
        {
            foreach (var peer in Peers.ToArray())
            {
                // Once the last slice has been acknowledged, bound how long a
                // stopped loader can keep the whole factory paused.
                if (peer.Link.Idle && Connecting.Contains(peer))
                {
                    if (!loadingSince.TryGetValue(peer.UniversalId, out long started))
                        loadingSince[peer.UniversalId] = PeerLink.Now;
                    else if (PeerLink.Now - started > 180000) peer.Link.Fail("Snapshot load timed out");
                }
                else loadingSince.Remove(peer.UniversalId);
                peer.Link.Metrics.SimulationTicks = Clock.FinishedAt;
                try { peer.Link.Pump(PeerLink.Now); }
                catch (Exception ex) { peer.Link.Fail(ex.ToString()); }
                if (peer.Link.Failure == null) continue;
                if (!closing.Add(peer.UniversalId)) continue;
                Shapez2Multiplayer.logger.Error.Log($"Disconnecting peer {peer.UniversalId}: {peer.Link.Failure}");
                OnDisconnected(peer);
                peer.Close();
            }
            // Service() runs before PumpLinks. Flush now to avoid one frame
            // of extra latency and keep next-frame repeats in a new datagram.
            foreach (var manager in _socketManagers)
                if (manager is ENetSocketManager enet && enet.Valid) enet.host.Flush();
        }

        private readonly HashSet<uint> closing = new HashSet<uint>();
        public void OnMessage(IConnection connection, byte[] frame)
        {
            var link = connection.Link;
            if (link.Failure != null) return;
            try
            {
                bool wasReady = link.Ready;
                byte[]? data = link.Receive(frame, out bool transient);
                if (!wasReady && link.Ready) OnConnected(connection);
                if (data != null) ProcessMessage(connection, data, transient);
                while (link.TryTakeNext(out var next)) ProcessMessage(connection, next, false);
            }
            catch (Exception ex) { link.Fail(ex.ToString()); }
        }

        private void ProcessMessage(IConnection connection, byte[] data, bool transient)
        {
            if (data.Length < 2 || data[0] != 0) throw new InvalidDataException("Unexpected routed packet");
            Packet type = (Packet)data[1];
            if (transient != (type == Packet.Cursor)) throw new InvalidDataException("Invalid message lane");
            if (type == Packet.PlayerInfo || type == Packet.FinishedConnecting)
            {
                if (!Connecting.Contains(connection)) throw new InvalidDataException("Duplicate session setup");
                PacketExtensions.Decode(data).Handle(connection);
                return;
            }
            if (!type.MayRelay() && type != Packet.PlayerAction && type != Packet.LevelUpPlayerLevelGoal)
                throw new InvalidDataException("Host-only packet");
            if (Connecting.Contains(connection))
            {
                if (type.IsPreview()) return;
                throw new InvalidDataException("Client is not ready");
            }
            if (type.IsPreview())
            {
                if (Connecting.Count == 0) Dispatch(connection, data);
                return;
            }
            // Do not resolve coordinates until all earlier edits have executed.
            if (deferred.Count >= 4096 || data.Length > PeerLink.MaxMessage - deferredBytes)
                throw new InvalidDataException("Pending command queue full");
            deferred.Enqueue((connection, data));
            deferredBytes += data.Length;
        }

        public void ApplyPending()
        {
            if (Connecting.Count != 0) return;
            for (int i = 0; i < 128 && deferred.Count != 0; i++)
            {
                var (peer, data) = deferred.Dequeue();
                deferredBytes -= data.Length;
                if (peer.Link.Failure == null && PlayersDrawers.ContainsKey(peer.UniversalId)) Dispatch(peer, data);
            }
            FlushResearch();
        }

        private void Dispatch(IConnection peer, byte[] data)
        {
            var type = (Packet)data[1];
            try
            {
                var packet = PacketExtensions.Decode(data);
                packet.Handle(peer);
                // Relay the exact bytes, including configuration payloads and sender identity.
                if (type.MayRelay())
                {
                    if (type == Packet.UpdateBuildingConfiguration) FlushTime();
                    byte[] routed = PacketExtensions.WithOrigin(data, peer.UniversalId);
                    Broadcast(routed, type, c => c != peer || type == Packet.UpdateBuildingConfiguration);
                }
            }
            catch (StaleEditException ex)
            {
                Shapez2Multiplayer.logger.Warning?.Log($"Skipped stale {type}: {ex.Message}");
            }
            catch (Exception ex)
            {
                if (type.IsPreview()) Shapez2Multiplayer.logger.Warning.Log($"Skipped {type}: {ex.Message}");
                else peer.Link.Fail(ex.ToString());
            }
        }

        private bool Broadcast(byte[] data, Packet type, Func<IConnection, bool>? include = null)
        {
            bool success = true;
            foreach (var peer in Connected)
            {
                if (include != null && !include(peer)) continue;
                if (Connecting.Contains(peer) && type != Packet.Savegame && type != Packet.UpdateConnectionInfo &&
                    type != Packet.DisconnectReason && type != Packet.UniversalID) continue;
                if (!peer.Send(data, type)) success = false;
            }
            return success;
        }

        private bool SendWhere(IPacket packet, Func<IConnection, bool>? include = null)
        {
            var type = PacketExtensions.GetFromType(packet.GetType());
            if (type == Packet.UpdateBuildingConfiguration) FlushTime();
            if (type.IsPreview() && Connecting.Count > 0) return false;
            byte[]? data = PacketExtensions.Encode(packet);
            return data == null || Broadcast(data, type, include);
        }

        public bool SendToAll(IPacket packet) => SendWhere(packet);
        public void SendToAllExcept(IPacket packet, IConnection excluded) => SendWhere(packet, c => c != excluded);
        public void SendToAllExcept(IPacket packet, List<IConnection> excluded) => SendWhere(packet, c => !excluded.Contains(c));
        public void SendTo(IPacket packet, IConnection peer) => SendWhere(packet, c => c == peer);
        public void SendTo(IPacket packet, List<IConnection> peers) => SendWhere(packet, peers.Contains);

        public void ForceUpdateCursor()
        {
            SyncCursorTimer = 0.0f;
            var cursorState = Shapez2Multiplayer.GameCursorManager._State;
            if (ScreenUtils.TryGetWorldCoordinate(Shapez2Multiplayer.GameSessionOrchestrator.Viewport, Shapez2Multiplayer.GameSessionOrchestrator.Viewport.CursorScreenPosition, out var cursorWorldPosition))
            {
                LastCursorState = cursorState;
                LastCursorWorldPosition = (float3)cursorWorldPosition;
                SendToAll(new CursorPacket((float3)cursorWorldPosition, cursorState));
            }
            var viewportIslandLayer = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.IslandLayer;
            var viewportBuildingLayer = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.BuildingLayer;
            var viewportShowAllBuildingLayers = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.ShowAllBuildingLayers;
            var viewportShowAllIslandLayers = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.ShowAllIslandLayers;
            LastViewportIslandLayer = viewportIslandLayer;
            LastViewportBuildingLayer = viewportBuildingLayer;
            LastViewportShowAllBuildingLayers = viewportShowAllBuildingLayers;
            LastViewportShowAllIslandLayers = viewportShowAllIslandLayers;
            SendToAll(new ViewportPropertyChangedPacket(viewportIslandLayer, viewportBuildingLayer, viewportShowAllBuildingLayers, viewportShowAllIslandLayers));
            SendToAll(new PlayerInteractionStateChangedPacket(Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.State));
        }
        public float PingUpdateTimer = 0.0f;
        public float SyncResearchTimer = 0.0f;
        float MassSelectionsTimer = 0.0f;
        float SyncLobbyDataTimer = 0.0f;
        float SyncCursorTimer = 0.0f;
        const float PING_UPDATE_TIME = 5.0f;
        const float SYNC_RESEARCH_TIME = 5f;
        const float SYNC_MASS_SELECTIONS_TIME = 1.0f;
        const float SYNC_LOBBY_DATA_TIME = 60.0f * 5f;
        const float SYNC_CURSOR_TIME = 0.1f;
        float cursorHeartbeat;
        CursorHoverState? LastCursorState;
        float3? LastCursorWorldPosition;
        short? LastViewportIslandLayer;
        short? LastViewportBuildingLayer;
        bool? LastViewportShowAllBuildingLayers;
        bool? LastViewportShowAllIslandLayers;
        public void Update()
        {
            lock (_socketManagers)
            {
                foreach (var sm in _socketManagers.ToList()) // the lock will not work for some reason so just use a copy
                {
                    if (sm.Valid) sm.Update();
                }
            }
            PumpLinks();
            if (Connecting.Count > 0 || Connected.Count == 0) return;
            PingUpdateTimer += Time.unscaledDeltaTime;
            if (PingUpdateTimer >= PING_UPDATE_TIME)
            {
                PingUpdateTimer = 0.0f;
                SendToAll(new UpdateConnectionInfoPacket(Connected.Select(c => new InfoConnection(c)).ToList(), new List<uint>()));
            }
            SyncResearchTimer += Time.unscaledDeltaTime;
            if (SyncResearchTimer >= SYNC_RESEARCH_TIME) ResearchDirty = true;
            MassSelectionsTimer += Time.deltaTime;
            if (MassSelectionsTimer >= SYNC_MASS_SELECTIONS_TIME)
            {
                MassSelectionsTimer = 0.0f;
                SendToAll(new UpdateBuildingMassSelectionPacket(Shapez2Multiplayer.HUDBuildingMassSelection, Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.BuildingSelection.ToList()));
                SendToAll(new UpdateIslandMassSelectionPacket(Shapez2Multiplayer.HUDIslandMassSelection, Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.IslandSelection.ToList()));
            }
            SyncLobbyDataTimer += Time.deltaTime;
            if (SyncLobbyDataTimer >= SYNC_LOBBY_DATA_TIME)
            {
                SyncLobbyDataTimer = 0.0f;
                MultiplayerCore.RefreshLobbyData();
            }
            cursorHeartbeat += Time.unscaledDeltaTime;
            SyncCursorTimer += Time.unscaledDeltaTime;
            if (SyncCursorTimer >= SYNC_CURSOR_TIME)
            {
                SyncCursorTimer = 0.0f;
                var cursorState = Shapez2Multiplayer.GameCursorManager._State;
                if (ScreenUtils.TryGetWorldCoordinate(Shapez2Multiplayer.GameSessionOrchestrator.Viewport, Shapez2Multiplayer.GameSessionOrchestrator.Viewport.CursorScreenPosition, out var cursorWorldPosition) && (cursorHeartbeat >= 1f || cursorState != LastCursorState || !((float3)cursorWorldPosition).Equals(LastCursorWorldPosition)))
                {
                    cursorHeartbeat = 0;
                    LastCursorState = cursorState;
                    LastCursorWorldPosition = (float3)cursorWorldPosition;
                    SendToAll(new CursorPacket((float3)cursorWorldPosition, cursorState));
                }
                var viewportIslandLayer = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.IslandLayer;
                var viewportBuildingLayer = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.BuildingLayer;
                var viewportShowAllBuildingLayers = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.ShowAllBuildingLayers;
                var viewportShowAllIslandLayers = Shapez2Multiplayer.GameSessionOrchestrator.Viewport.ShowAllIslandLayers;
                if (viewportIslandLayer != LastViewportIslandLayer || viewportBuildingLayer != LastViewportBuildingLayer || viewportShowAllBuildingLayers != LastViewportShowAllBuildingLayers || viewportShowAllIslandLayers != LastViewportShowAllIslandLayers)
                {
                    LastViewportIslandLayer = viewportIslandLayer;
                    LastViewportBuildingLayer = viewportBuildingLayer;
                    LastViewportShowAllBuildingLayers = viewportShowAllBuildingLayers;
                    LastViewportShowAllIslandLayers = viewportShowAllIslandLayers;
                    SendToAll(new ViewportPropertyChangedPacket(viewportIslandLayer, viewportBuildingLayer, viewportShowAllBuildingLayers, viewportShowAllIslandLayers));
                }
            }
        }
    }
}
