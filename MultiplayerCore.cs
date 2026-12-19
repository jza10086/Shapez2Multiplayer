using Core.Localization;
using Cysharp.Threading.Tasks;
using ENet;
using Game.Core.Modding;
using Shapez2Multiplayer.Packets;
using Steamworks;
using Steamworks.Data;
using System;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace Shapez2Multiplayer
{
    public static class MultiplayerCore
    {
        public static ShapezSocketManager? socketManager;
        public static ShapezConnectionManager? connectionManager;
        public static Lobby? Lobby;
        public static bool InLobby => Lobby != null || socketManager != null || connectionManager != null;
        public static bool Hosting => socketManager != null;
        public static bool Client => connectionManager != null;
        public static uint CurrentUniversalId = 1;
        internal static readonly bool LoopbackOnly = Environment.GetCommandLineArgs()
            .Contains("--mp-loopback", StringComparer.OrdinalIgnoreCase);
        private static ushort DirectPort()
        {
            const string arg = "--mp-loopback-port=";
            if (LoopbackOnly)
            {
                var value = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(arg, StringComparison.OrdinalIgnoreCase));
                if (value != null)
                {
                    if (ushort.TryParse(value.Substring(arg.Length), out ushort port) && port >= 1024) return port;
                    throw new ArgumentException("Local multiplayer port must be between 1024 and 65535");
                }
            }
            return 7777;
        }

        internal static bool SteamAvailable => !LoopbackOnly && !GameEnvironment.IsStoreSdkDisabled && SteamClient.IsValid;
        private static string? directHost;
        private static long retryAfter;
        public static bool CanRefresh => connectionManager?.FinishedConnecting == true &&
            !connectionManager.RefreshRequested && !ActionSync.HasPending && Networking.PeerLink.Now >= retryAfter;
        private static int sessionGeneration;
        public static HUDDialogSimpleInfo? ConnectingDialog;
        //public static ServiceProfile? serviceProfile;
        //public static ServiceDiscovery? serviceDiscovery;
        public static void Initialize()
        {
            if (!ENet.Library.Initialize()) throw new InvalidOperationException("Failed to initialize ENet");
            if (LoopbackOnly) Application.runInBackground = true;
            if (!SteamAvailable) return;
            SteamFriends.OnGameLobbyJoinRequested += async (lobby, friend) =>
            {
                Shapez2Multiplayer.logger.Info?.Log("Received lobby join request from friend: " + friend + " for lobby: " + lobby.Id);
                await JoinLobby(lobby);
            };
            SteamNetworkingUtils.SendBufferSize = 4 * 1024 * 1024;
        }
        public static async Task JoinLobby(Lobby lobby)
        {
            if (!SteamAvailable || !CanJoin())
            {
                Shapez2Multiplayer.logger.Info?.Log("Cannot join lobby in this state");
                return;
            }
            ConnectingDialog = Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab);
            ConnectingDialog.Init("multiplayer.connecting-dialog.title".T(), "multiplayer.connecting-dialog.description".T(), "multiplayer.connecting-dialog.cancel".T());
            ConnectingDialog.OnClosed.Register(DialogClosed);
            directHost = null;
            int attempt = ++sessionGeneration;
            var enter = await lobby.Join();
            if (attempt != sessionGeneration || ConnectingDialog == null)
            {
                if (enter == RoomEnter.Success) lobby.Leave();
                return;
            }
            if (enter == RoomEnter.Success)
            {
                Shapez2Multiplayer.logger.Info?.Log("Successfully joined lobby: " + lobby.Id);
                try
                {
                    if (lobby.GetData("protocol") != Networking.PeerLink.Version)
                        throw new InvalidOperationException("Incompatible multiplayer protocol. Install the same fork on all peers.");
                    Lobby = lobby;
                    connectionManager = new ShapezConnectionManager(SteamNetworkingSockets.ConnectRelay<SteamConnectionManager>(lobby.Owner.Id, 0));
                    connectionManager.Disconnected += reason => Disconnect(reason);
                }
                catch (Exception ex)
                {
                    ConnectingDialog.OnClosed.Unregister(DialogClosed);
                    ConnectingDialog.Close();
                    ConnectingDialog = null;
                    Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab).Init("multiplayer.failedtoconnect-dialog.title".T(), "multiplayer.failedtoconnect-dialog.description".T());
                    Shapez2Multiplayer.MainMenuStateManagerUISoundPlayer.PlayError();
                    Shapez2Multiplayer.logger.Error.Log("Failed to connect to server");
                    Shapez2Multiplayer.logger.Exception.LogException(ex);
                    lobby.Leave();
                    Lobby = null;
                }
            }
            else
            {
                ConnectingDialog.OnClosed.Unregister(DialogClosed);
                ConnectingDialog.Close();
                ConnectingDialog = null;
                Shapez2Multiplayer.logger.Error?.Log("Failed to join lobby: " + lobby.Id + " with error: " + enter);
                Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab).Init("multiplayer.failedtoconnect-dialog.title".T(), "multiplayer.failedtoconnect-dialog.description".T());
                Shapez2Multiplayer.MainMenuStateManagerUISoundPlayer.PlayError();
                Lobby = null;
            }
        }
        public static void DialogClosed()
        {
            ConnectingDialog = null;
            Disconnect(canReturnToMenu: false);
        }
        public static bool CanJoin()
        {
            return !InLobby && ConnectingDialog == null && Shapez2Multiplayer.Game.IsGameInMainMenu();
        }
        public static async Task CreateLobby(bool steam = true, bool ENet = true)
        {
            if (!Shapez2Multiplayer.Game.IsGameInSession(out IGameStartOptions _) || !(Shapez2Multiplayer.CurrentSubOrchestrator is GameSessionOrchestrator GameSessionOrchestrator) || (InLobby && !Hosting))
            {
                return;
            }
            steam &= SteamAvailable;
            if (!steam && !ENet) throw new InvalidOperationException("No multiplayer transport is available");
            if (steam && !(Hosting && socketManager.SocketManagers.Any(s => s is SteamSocketManager)))
            {
                if (Hosting)
                {
                    socketManager.AddSocketManager(SteamNetworkingSockets.CreateRelaySocket<SteamSocketManager>(0));
                } else
                {
                    Shapez2Multiplayer.SimulationSpeed.Speed = 1f;
                    socketManager = new ShapezSocketManager(SteamNetworkingSockets.CreateRelaySocket<SteamSocketManager>(0));
                }
                var pendingHost = socketManager;
                var lobby = await SteamMatchmaking.CreateLobbyAsync();
                if (socketManager != pendingHost)
                {
                    lobby?.Leave();
                    return;
                }
                if (!lobby.HasValue)
                {
                    Shapez2Multiplayer.logger.Error?.Log("Failed to create lobby");
                    if (pendingHost.SocketManagers.Count == 1) Disconnect(canReturnToMenu: false);
                    return;
                }
                Lobby = lobby;
                lobby.Value.SetFriendsOnly();
                lobby.Value.SetJoinable(true);
                Shapez2Multiplayer.logger.Info?.Log("Lobby created with id: " + lobby.Value.Id);
            }
            if (ENet && !(Hosting && socketManager.SocketManagers.Any(s => s is ENetSocketManager)))
            {
                var server = new Host();
                try
                {
                    var bind = new Address { Port = DirectPort() };
                    if (LoopbackOnly && !bind.SetIP("127.0.0.1"))
                        throw new InvalidOperationException("Cannot bind ENet to loopback");
                    server.Create(bind, 100, 3);
                }
                catch
                {
                    server.Dispose();
                    throw;
                }
                if (Hosting)
                {
                    socketManager.AddSocketManager(new ENetSocketManager(server));
                }
                else
                {
                    Shapez2Multiplayer.SimulationSpeed.Speed = 1f;
                    socketManager = new ShapezSocketManager(new ENetSocketManager(server));
                }
                Shapez2Multiplayer.logger.Info?.Log($"Started ENet server on port {DirectPort()}");
                //serviceDiscovery = new ServiceDiscovery();
            }
            try
            {
                RefreshLobbyData();
            }
            catch (Exception ex)
            {
                Shapez2Multiplayer.logger.Warning?.Log("Failed to refresh lobby data");
                Shapez2Multiplayer.logger.Warning?.LogException(ex);
            }
            if (Hosting)
            {
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinAdded.Register(MultiplayerEvents.OnPinAdded);
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinRemoved.Register(MultiplayerEvents.OnPinRemoved);
                ((IEntityPlacementStateController)Shapez2Multiplayer.EntityPlacementRunner).OnPlacementDataChanged.Register(MultiplayerEvents.OnPlacementDataChanged);
                Shapez2Multiplayer.Research.LinearUpgradeManager.OnChanged.Register(MultiplayerEvents.OnResearchLinearUpgradeManagerChanged);
                Shapez2Multiplayer.Research.PlayerLevel.OnLevelChanged.Register(MultiplayerEvents.OnResearchPlayerLevelManagerChanged);
                Shapez2Multiplayer.Research.PlayerLevelGoals.OnChanged.Register(MultiplayerEvents.OnResearchPlayerLevelGoalManagerChanged);
                Shapez2Multiplayer.Research.Progress.OnChanged.Register(MultiplayerEvents.OnResearchUnlockProgressManagerChanged);
                Shapez2Multiplayer.Research.UnlockManager.OnResearchManuallyUnlockedByPlayer.Register(MultiplayerEvents.OnResearchUnlockManagerResearchManuallyUnlockedByPlayer);
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.OnStateChanged.Register(MultiplayerEvents.OnPlayerInteractionStateChanged);
                Shapez2Multiplayer.PlayerWaypoints?.OnWaypointAdded.Register(MultiplayerEvents.OnWaypointAdded);
                Shapez2Multiplayer.PlayerWaypoints?.OnWaypointChanged.Register(MultiplayerEvents.OnWaypointChanged);
                Shapez2Multiplayer.PlayerWaypoints?.OnWaypointRemoved.Register(MultiplayerEvents.OnWaypointRemoved);
            }
        }
        public static void RefreshLobbyData()
        {
            if (Lobby.HasValue)
            {
                Lobby.Value.SetData("name", Shapez2Multiplayer.Savegame.Name);
                Lobby.Value.SetData("protocol", Networking.PeerLink.Version);
                Lobby.Value.SetData("gamever", ((int)Savegame.CurrentVersion).ToString());
                Lobby.Value.SetData("appsourceversion", GameEnvironmentManager.Version);
                Lobby.Value.SetData("appsourceenvironment", GameEnvironment.BuildConfiguration.ToString());
                Lobby.Value.SetData("appsourcestore", GameEnvironment.Store.ToString());
                IModdingFramework moddingFramework = Shapez2Multiplayer.GameSessionOrchestratorDependencyContainer.Resolve<IModdingFramework>();
                Lobby.Value.SetData("modver", moddingFramework.Context.ExecutableMods.FirstOrDefault(mod => mod.EntryPoint is Shapez2Multiplayer).Metadata.Version.ToString());
                Lobby.Value.SetData("mode", Shapez2Multiplayer.Mode.BaseId.Id);
                Lobby.Value.SetData("scenario", Shapez2Multiplayer.Mode.Scenario.UniqueId.Id);
                Lobby.Value.SetData("difficultyresearchshapecost", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.ResearchShapeCostMultiplier.ToString());
                Lobby.Value.SetData("difficultychunklimit", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.ChunkLimitMultiplier.ToString());
                Lobby.Value.SetData("difficultyblueprintcost", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.BlueprintCostMultiplier.ToString());
                Lobby.Value.SetData("playtime", Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.TotalPlaytime.ToString());
                Lobby.Value.SetData("research", Shapez2Multiplayer.Research.Progress.ComputeProgress().ToString());
                Lobby.Value.SetData("structurecount", Shapez2Multiplayer.MapModel.BuildingCount.ToString());
                Lobby.Value.SetData("gamerules", Shapez2Multiplayer.ActiveRules.Count.ToString());
                Lobby.Value.SetData("mods", JsonUtility.ToJson(Savegame.SerializeModSignature(Shapez2Multiplayer.CreateModSignature(moddingFramework.Context.ResolvedMods), moddingFramework)));
                Lobby.Value.SetData("cheatsused", Shapez2Multiplayer.Savegame.CheatsEnabled.ToString());
                Lobby.Value.SetData("completed", Shapez2Multiplayer.Research.Layout.Levels.All(l => Shapez2Multiplayer.Research.Progress.IsUnlocked(l)).ToString());
                Lobby.Value.SetData("uid", Shapez2Multiplayer.SavegameOptionsManager.Uid);
            }
            //if (serviceDiscovery != null)
            //{
            //    var newProfile = new ServiceProfile(
            //        Shapez2Multiplayer.Savegame.Name,
            //        "_Shapez2Multiplayer._udp",
            //        7777
            //    );
            //    newProfile.AddProperty("name", Shapez2Multiplayer.Savegame.Name);
            //    newProfile.AddProperty("gamever", ((int)Savegame.CurrentVersion).ToString());
            //    newProfile.AddProperty("appsourceversion", GameEnvironmentManager.Version);
            //    newProfile.AddProperty("appsourceenvironment", GameEnvironment.BuildConfiguration.ToString());
            //    newProfile.AddProperty("appsourcestore", GameEnvironment.Store.ToString());
            //    IModdingFramework moddingFramework = Shapez2Multiplayer.GameSessionOrchestratorDependencyContainer.Resolve<IModdingFramework>();
            //    newProfile.AddProperty("modver", moddingFramework.Context.ExecutableMods.FirstOrDefault(mod => mod.EntryPoint is Shapez2Multiplayer).Metadata.Version.ToString());
            //    newProfile.AddProperty("mode", Shapez2Multiplayer.Mode.BaseId.Id);
            //    newProfile.AddProperty("scenario", Shapez2Multiplayer.Mode.Scenario.UniqueId.Id);
            //    newProfile.AddProperty("difficultyresearchshapecost", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.ResearchShapeCostMultiplier.ToString());
            //    newProfile.AddProperty("difficultychunklimit", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.ChunkLimitMultiplier.ToString());
            //    newProfile.AddProperty("difficultyblueprintcost", Shapez2Multiplayer.Mode.Parameters.DifficultyParameters.BlueprintCostMultiplier.ToString());
            //    newProfile.AddProperty("playtime", Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.TotalPlaytime.ToString());
            //    newProfile.AddProperty("research", Shapez2Multiplayer.Research.Progress.ComputeProgress().ToString());
            //    newProfile.AddProperty("structurecount", Shapez2Multiplayer.MapModel.BuildingCount.ToString());
            //    newProfile.AddProperty("gamerules", Shapez2Multiplayer.ActiveRules.Count.ToString());
            //    newProfile.AddProperty("mods", JsonUtility.ToJson(Savegame.SerializeModSignature(Shapez2Multiplayer.CreateModSignature(moddingFramework.Context.ResolvedMods), moddingFramework)));
            //    newProfile.AddProperty("cheatsused", Shapez2Multiplayer.Savegame.CheatsEnabled.ToString());
            //    newProfile.AddProperty("completed", Shapez2Multiplayer.Research.Layout.Levels.All(l => Shapez2Multiplayer.Research.Progress.IsUnlocked(l)).ToString());
            //    newProfile.AddProperty("uid", Shapez2Multiplayer.SavegameOptionsManager.Uid);
            //    if (serviceProfile != null) serviceDiscovery.Unadvertise(serviceProfile);
            //    serviceProfile = newProfile;
            //    serviceDiscovery.Advertise(serviceProfile);
            //    serviceDiscovery.Announce(serviceProfile);
            //}
        }
        public static bool SendToAll(IPacket packet)
        {
            return (socketManager?.SendToAll(packet) ?? false) || ((connectionManager?.SendToAll(packet)) ?? false);
        }
        public static Task DirectConnect(string addressStr)
        {
            if (!CanJoin()) return Task.CompletedTask;
            if (LoopbackOnly) addressStr = "127.0.0.1";
            directHost = addressStr;
            sessionGeneration++;
            ConnectingDialog = Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab);
            ConnectingDialog.Init("multiplayer.connecting-dialog.title".T(), "multiplayer.connecting-dialog.description".T(), "multiplayer.connecting-dialog.cancel".T());
            ConnectingDialog.OnClosed.Register(DialogClosed);
            var client = new Host();
            try
            {
                var address = new Address { Port = DirectPort() };
                if (!address.SetIP(addressStr)) throw new ArgumentException("Invalid direct-connect address");
                client.Create();
                Peer peer = client.Connect(address, 3);
                connectionManager = new ShapezConnectionManager(new ENetConnectionManager(client, peer));
                connectionManager.Disconnected += reason => Disconnect(reason);
            }
            catch (Exception ex)
            {
                client.Dispose();
                Shapez2Multiplayer.logger.Error?.Log($"Direct connection failed: {ex.Message}");
                Disconnect(DisconnectReason.Lostconnection, canReturnToMenu: false);
                Shapez2Multiplayer.MainMenuOrchestratorDialogStack!.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab)
                    .Init("multiplayer.failedtoconnect-dialog.title".T(), "multiplayer.failedtoconnect-dialog.description".T());
            }
            return Task.CompletedTask;
        }
        public static void Disconnect(DisconnectReason disconnectReason = DisconnectReason.None, bool canReturnToMenu = true)
        {
            try
            {
                if (socketManager != null)
                {
                    Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinAdded.Unregister(MultiplayerEvents.OnPinAdded);
                    Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinRemoved.Unregister(MultiplayerEvents.OnPinRemoved);
                    ((IEntityPlacementStateController)Shapez2Multiplayer.EntityPlacementRunner).OnPlacementDataChanged.Unregister(MultiplayerEvents.OnPlacementDataChanged);
                    Shapez2Multiplayer.Research.LinearUpgradeManager.OnChanged.Unregister(MultiplayerEvents.OnResearchLinearUpgradeManagerChanged);
                    Shapez2Multiplayer.Research.PlayerLevel.OnLevelChanged.Unregister(MultiplayerEvents.OnResearchPlayerLevelManagerChanged);
                    Shapez2Multiplayer.Research.PlayerLevelGoals.OnChanged.Unregister(MultiplayerEvents.OnResearchPlayerLevelGoalManagerChanged);
                    Shapez2Multiplayer.Research.Progress.OnChanged.Unregister(MultiplayerEvents.OnResearchUnlockProgressManagerChanged);
                    Shapez2Multiplayer.Research.UnlockManager.OnResearchManuallyUnlockedByPlayer.Unregister(MultiplayerEvents.OnResearchUnlockManagerResearchManuallyUnlockedByPlayer);
                    Shapez2Multiplayer.GameSessionOrchestrator?.LocalPlayer.InteractionState.OnStateChanged.Unregister(MultiplayerEvents.OnPlayerInteractionStateChanged);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointAdded.Unregister(MultiplayerEvents.OnWaypointAdded);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointChanged.Unregister(MultiplayerEvents.OnWaypointChanged);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointRemoved.Unregister(MultiplayerEvents.OnWaypointRemoved);
                    if (socketManager.Connecting.Count > 0) new PausePacket(false).Handle(null);
                    MultiplayerCore.socketManager.SendToAll(new DisconnectReasonPacket(MultiplayerCore.DisconnectReason.SessionClosed));
                    socketManager.PumpLinks();
                    foreach (var sm in socketManager.SocketManagers)
                    {
                        sm.Update();
                        sm.Close();
                    }
                    HUDMultiplayerPausePanel.instance.ClearPlayers();
                    socketManager = null;
                }
                bool wasClient = Client;
                var previousLobby = Lobby;
                string? previousHost = directHost;
                int generation = sessionGeneration;
                directHost = null;
                if (connectionManager != null)
                {
                    Shapez2Multiplayer.GameSessionOrchestrator?.LocalPlayer.HUDData.Pins.OnPinAdded.Unregister(MultiplayerEvents.OnPinAdded);
                    Shapez2Multiplayer.GameSessionOrchestrator?.LocalPlayer.HUDData.Pins.OnPinRemoved.Unregister(MultiplayerEvents.OnPinRemoved);
                    ((IEntityPlacementStateController?)Shapez2Multiplayer.EntityPlacementRunner)?.OnPlacementDataChanged.Unregister(MultiplayerEvents.OnPlacementDataChanged);
                    Shapez2Multiplayer.GameSessionOrchestrator?.LocalPlayer.InteractionState.OnStateChanged.Unregister(MultiplayerEvents.OnPlayerInteractionStateChanged);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointAdded.Unregister(MultiplayerEvents.OnWaypointAdded);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointChanged.Unregister(MultiplayerEvents.OnWaypointChanged);
                    Shapez2Multiplayer.PlayerWaypoints?.OnWaypointRemoved.Unregister(MultiplayerEvents.OnWaypointRemoved);
                    connectionManager.StopSeperateThread();
                    connectionManager.ConnectionManager.Close();
                    connectionManager = null;
                }
                ConnectingDialog?.OnClosed.Unregister(DialogClosed);
                ConnectingDialog?.Close();
                ConnectingDialog = null;
                Shapez2Multiplayer.YetToRecieveSavegame.Clear();
                ActionSync.Reset();
                PlacementIndicatorDataPacket.SentToAllConnections = false;
                Lobby?.Leave();
                Lobby = null;
                //if (serviceProfile != null) serviceDiscovery?.Unadvertise(serviceProfile);
                //serviceProfile = null;
                //serviceDiscovery?.Dispose();
                //serviceDiscovery = null;
                if (wasClient && canReturnToMenu && Shapez2Multiplayer.Game.IsGameInSession(out IGameStartOptions _))
                {
                    Shapez2Multiplayer.GameSessionOrchestrator.AudioManager.FadeOutMusic();
                    _ = ReturnToMenu();
                    async Task ReturnToMenu()
                    {
                        await Shapez2Multiplayer.GameFlowNavigator!.LoadMainMenu();
                        if (disconnectReason == DisconnectReason.None) return;
                        await UniTask.DelayFrame(1);
                        if (generation != sessionGeneration || !CanJoin()) return;
                        if (disconnectReason == DisconnectReason.Resync &&
                            Networking.PeerLink.Now >= retryAfter && (previousLobby.HasValue || previousHost != null))
                        {
                            // One recovery only. Never loop on an incompatible map or interrupt a new session.
                            retryAfter = Networking.PeerLink.Now + 120000;
                            if (previousLobby.HasValue) await JoinLobby(previousLobby.Value);
                            else await DirectConnect(previousHost!);
                            return;
                        }
                        Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab).Init("multiplayer.disconnected-dialog.title".T(), GetReasonTranslation(disconnectReason));
                        Shapez2Multiplayer.MainMenuStateManagerUISoundPlayer.PlayError();
                    }
                }
                else if (wasClient && Shapez2Multiplayer.Game.IsGameInMainMenu())
                {
                    if (disconnectReason == DisconnectReason.None) return;
                    Shapez2Multiplayer.MainMenuOrchestratorDialogStack.Show<HUDDialogSimpleInfo>(Globals.Resources.UIDialogSimpleInfoPrefab).Init("multiplayer.disconnected-dialog.title".T(), GetReasonTranslation(disconnectReason));
                    Shapez2Multiplayer.MainMenuStateManagerUISoundPlayer.PlayError();
                }
            } catch (Exception ex)
            {
                Shapez2Multiplayer.logger.Error.Log("Error while Disconnecting");
                Shapez2Multiplayer.logger.Exception.LogException(ex);
            }
        }
        public static IText GetReasonTranslation(DisconnectReason reason)
        {
            return reason switch
            {
                DisconnectReason.Resync => "multiplayer.disconnected-dialog.description-resync".T(),
                DisconnectReason.Timedout => "multiplayer.disconnected-dialog.description-timedout".T(),
                DisconnectReason.Kicked => "multiplayer.disconnected-dialog.description-kicked".T(),
                DisconnectReason.SessionClosed => "multiplayer.disconnected-dialog.description-sessionclosed".T(),
                _ => "multiplayer.disconnected-dialog.description-lostconnection".T(),
            };
        }
        public enum DisconnectReason : byte
        {
            None,
            Timedout,
            Lostconnection,
            Kicked,
            SessionClosed,
            Resync
        }
        public static async Task<Lobby[]?> FindFriendLobbies()
        {
            try
            {
                if (!SteamAvailable) return Array.Empty<Lobby>();
                //return await SteamMatchmaking.LobbyList.RequestAsync() ?? new Steamworks.Data.Lobby[0];
                return SteamFriends.GetFriends().Where(friend => friend.IsPlayingThisGame).Where(friend => friend.GameInfo?.Lobby.HasValue ?? false).Select(friend => friend.GameInfo.Value.Lobby.Value).ToArray();
            } catch (Exception ex)
            {
                Shapez2Multiplayer.logger.Error.Log("Failed to load friend lobbies.");
                Shapez2Multiplayer.logger.Exception.LogException(ex);
                return null;
            }
        }
        public static void Update()
        {
            socketManager?.Update();
            connectionManager?.Update();
        }
    }
}
