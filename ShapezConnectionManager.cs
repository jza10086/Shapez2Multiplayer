using Core.Localization;
using System.IO;
using System.Collections.Concurrent;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unity.Mathematics;
using UnityEngine;
using static Shapez2Multiplayer.MultiplayerCore;

namespace Shapez2Multiplayer
{
    public class ShapezConnectionManager
    {
        public IConnectionManager ConnectionManager;
        public MultiplayerCore.DisconnectReason? RecievedDisconnectReason;
        public event Action<DisconnectReason> Disconnected;
        public List<InfoConnection> Connections = new List<InfoConnection>();
        public Dictionary<uint, InfoConnection> ConnectionsDict = new Dictionary<uint, InfoConnection>();
        public event Action<InfoConnection> OtherPlayerConnected;
        public event Action<InfoConnection> OtherPlayerDisconnected;
        public uint UniversalId;
        public OtherPlayerEntityPlacementDrawer HostDrawer;
        public Dictionary<uint, OtherPlayerEntityPlacementDrawer> PlayersDrawers = new Dictionary<uint, OtherPlayerEntityPlacementDrawer>();
        public OtherPlayerHUDBuildingMassSelection HostBuildingMassSelection;
        public OtherPlayerHUDIslandMassSelection HostIslandMassSelection;
        public Dictionary<uint, OtherPlayerHUDBuildingMassSelection> PlayersBuildingMassSelections = new Dictionary<uint, OtherPlayerHUDBuildingMassSelection>();
        public Dictionary<uint, OtherPlayerHUDIslandMassSelection> PlayersIslandMassSelections = new Dictionary<uint, OtherPlayerHUDIslandMassSelection>();
        public readonly SimulationClock Clock = new SimulationClock();
        internal readonly FactorySync Factory = new FactorySync();
        public bool FinishedConnecting = false;
        public bool RefreshRequested;
        private volatile bool InSeperateThread;
        private readonly object serviceLock = new object();
        private readonly ConcurrentQueue<byte[]> frames = new ConcurrentQueue<byte[]>();
        private readonly Queue<byte[]> commands = new Queue<byte[]>();
        private int pendingBytes;
        private volatile bool lost;
        private DisconnectReason lostReason;
        public ShapezConnectionManager(IConnectionManager connectionManager)
        {
            ConnectionManager = connectionManager;
            ConnectionManager.ConnectedEvent += OnConnected;
            ConnectionManager.DisconnectedEvent += OnDisconnected;
            ConnectionManager.MessageEvent += frame =>
            {
                if (frames.Count >= 4096)
                {
                    ConnectionManager.Connection.Link.Fail("Receive queue capacity exceeded");
                    return;
                }
                frames.Enqueue(frame);
            };
        }
        public void OnConnected()
        {
            Shapez2Multiplayer.logger.Info?.Log("Connected to host!");
        }

        public void OnDisconnected(DisconnectReason reason)
        {
            lostReason = reason;
            lost = true;
        }

        public void OnOtherPlayerConnected(InfoConnection connection)
        {
            OtherPlayerConnected?.Invoke(connection);
            HUDMultiplayerPausePanel.instance?.AddPlayer(connection);
            if (connection.UniversalId != UniversalId && FinishedConnecting)
            {
                PlayersDrawers.Add(connection.UniversalId, Shapez2Multiplayer.CreateOtherPlayerEntityPlacementDrawer());
                PlayersBuildingMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDBuildingMassSelection(connection));
                PlayersIslandMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDIslandMassSelection(connection));
                PlacementIndicatorDataPacket.SentToAllConnections = false;
                ForceUpdateCursor();
            }
        }

        public void OnOtherPlayerDisconnected(InfoConnection connection)
        {
            OtherPlayerDisconnected?.Invoke(connection);
            HUDMultiplayerPausePanel.instance?.RemovePlayer(connection);
            if (!FinishedConnecting) return;
            PlayersDrawers.Remove(connection.UniversalId);
            PlayersBuildingMassSelections.Remove(connection.UniversalId);
            PlayersIslandMassSelections.Remove(connection.UniversalId);
            HUDMultiplayerCursors.Instance.RemoveCursor(connection);
            Shapez2Multiplayer.HUD.Events.ShowNotification.Invoke(new HUDNotificationData(HUDNotificationType.Info, "multiplayer.player-lost-connection".T().Bind("player-name", new RawText(connection.Name))));
        }

        private void PollFrames(PeerLink link)
        {
            while (frames.TryDequeue(out var frame))
            {
                var data = link.Receive(frame, out bool transient);
                if (data != null) ProcessMessage(data, transient);
                while (link.TryTakeNext(out var next)) ProcessMessage(next, false);
            }
        }

        private void ProcessMessage(byte[] data, bool transient)
        {
            Packet type = PacketExtensions.PacketFromData(data);
            if (transient != (type == Packet.Cursor)) throw new InvalidDataException("Invalid message lane");
            if (type.IsPreview())
            {
                if (FinishedConnecting)
                {
                    try { Dispatch(data); }
                    catch (Exception ex) { Shapez2Multiplayer.logger.Warning.Log($"Skipped {type}: {ex.Message}"); }
                }
                return;
            }
            if (type == Packet.Savegame)
            {
                if (loading || FinishedConnecting) throw new InvalidDataException("Unexpected save");
                loading = true;
                Dispatch(data);
            }
            else if (type == Packet.UniversalID || type == Packet.UpdateConnectionInfo ||
                     type == Packet.Pause || type == Packet.DisconnectReason)
            {
                if (type == Packet.Pause && !FinishedConnecting) throw new InvalidDataException("Unexpected pause");
                Dispatch(data);
            }
            else
            {
                if (!FinishedConnecting || commands.Count >= 4096 || data.Length > PeerLink.MaxMessage - pendingBytes)
                    throw new InvalidDataException("Unexpected or oversized command queue");
                commands.Enqueue(data);
                pendingBytes += data.Length;
            }
        }

        private bool loading;
        public void ApplyPending()
        {
            if (RefreshRequested || !FinishedConnecting || ConnectionManager.Connection.Link.Failure != null) return;
            try
            {
                for (int i = 0; i < 128 && commands.Count > 0; i++)
                {
                    if (Clock.Pending > 0 && (Clock.BoundaryPending || PacketExtensions.PacketFromData(commands.Peek()) != Packet.SimulationStep ||
                        Clock.Pending >= Game.Core.Simulation.SimulationConstants.MaxSimulatorIncrement.Value)) break;
                    byte[] data = commands.Dequeue();
                    pendingBytes -= data.Length;
                    Dispatch(data);
                }
            }
            catch (Exception ex) when (ex is StaleEditException || ex is MapDivergenceException)
            {
                Shapez2Multiplayer.logger.Warning?.Log($"Refreshing the host snapshot: {ex.Message}");
                RefreshRequested = true;
            }
            catch (Exception ex) { ConnectionManager.Connection.Link.Fail(ex.ToString()); }
        }

        private void Dispatch(byte[] data)
        {
            var packet = PacketExtensions.Decode(data, out uint? from);
            InfoConnection? origin = null;
            if (from.HasValue && !ConnectionsDict.TryGetValue(from.Value, out origin) &&
                PacketExtensions.PacketFromData(data).IsPreview()) return;
            if (packet is UpdateBuildingConfigurationPacket)
                ActionSync.ApplyConfiguration(() => packet.Handle(null, origin));
            else packet.Handle(null, origin);
        }

        public bool SendToAll(IPacket packet) => Send(packet);
        public bool Send(IPacket packet)
        {
            var type = PacketExtensions.GetFromType(packet.GetType());
            if (RefreshRequested || (!FinishedConnecting && type != Packet.FinishedConnecting)) return false;
            var encoded = PacketExtensions.Encode(packet);
            return encoded == null || ConnectionManager.Connection.Send(encoded, type);
        }

        public void ForceUpdateCursor()
        {
            if (Shapez2Multiplayer.GameSessionOrchestrator == null) return;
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
        float MassSelectionsTimer = 0.0f;
        float SyncCursorTimer = 0.0f;
        const float SYNC_MASS_SELECTIONS_TIME = 1.0f;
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
            if (RefreshRequested && !lost)
            {
                MultiplayerCore.Disconnect(DisconnectReason.Resync);
                return;
            }
            if (!InSeperateThread && !lost)
            {
                lock (serviceLock) ConnectionManager.Update();
            }
            var link = ConnectionManager.Connection?.Link;
            if (link != null)
            {
                try
                {
                    PollFrames(link);
                    lock (serviceLock)
                    {
                        link.Metrics.SimulationTicks = Clock.FinishedAt;
                        link.Pump(PeerLink.Now);
                        if (ConnectionManager is ENetConnectionManager enet && enet.Connected) enet.host.Flush();
                    }
                    if (link.TotalBytes != 0 && MultiplayerCore.ConnectingDialog != null)
                    {
                        var progress = new RawText($" {link.ReceivedBytes / 1024}/{link.TotalBytes / 1024} KiB");
                        MultiplayerCore.ConnectingDialog.Init("multiplayer.connecting-dialog.title".T(),
                            new CombinedText("multiplayer.connecting-dialog.recieving-data".T(), progress),
                            "multiplayer.connecting-dialog.cancel".T());
                    }
                }
                catch (Exception ex) { link.Fail(ex.ToString()); }
                if (link.Failure != null)
                {
                    Shapez2Multiplayer.logger.Error.Log($"Session stopped, rejoin for a fresh host save: {link.Failure}");
                    Disconnected(DisconnectReason.Lostconnection);
                    return;
                }
            }
            if (lost)
            {
                Disconnected(RecievedDisconnectReason ?? lostReason);
                return;
            }
            if (!FinishedConnecting) return;
            MassSelectionsTimer += Time.deltaTime;
            if (MassSelectionsTimer >= SYNC_MASS_SELECTIONS_TIME && Shapez2Multiplayer.GameSessionOrchestrator != null)
            {
                MassSelectionsTimer = 0.0f;
                SendToAll(new UpdateBuildingMassSelectionPacket(Shapez2Multiplayer.HUDBuildingMassSelection, Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.BuildingSelection.ToList()));
                SendToAll(new UpdateIslandMassSelectionPacket(Shapez2Multiplayer.HUDIslandMassSelection, Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.IslandSelection.ToList()));
            }
            cursorHeartbeat += Time.unscaledDeltaTime;
            SyncCursorTimer += Time.unscaledDeltaTime;
            if (SyncCursorTimer >= SYNC_CURSOR_TIME && Shapez2Multiplayer.GameSessionOrchestrator != null)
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

        public void StartSeperateThread()
        {
            // Only keep ENet alive during blocking scene load. Unity work stays on the main thread.
            if (!(ConnectionManager is ENetConnectionManager)) return;
            InSeperateThread = true;
            Task.Run(async () =>
            {
                try
                {
                    while (InSeperateThread && !lost)
                    {
                        lock (serviceLock)
                        {
                            if (!InSeperateThread) return;
                            ConnectionManager.Update();
                        }
                        await Task.Delay(50);
                    }
                }
                catch (Exception ex) { ConnectionManager.Connection.Link.Fail(ex.ToString()); }
            });
        }

        public void StopSeperateThread()
        {
            lock (serviceLock) InSeperateThread = false;
        }
    }
}
