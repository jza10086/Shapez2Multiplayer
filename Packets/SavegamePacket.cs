using Core.Localization;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using Game.Core.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using static Shapez2Multiplayer.MultiplayerCore;

namespace Shapez2Multiplayer.Packets
{
    public class SavegamePacket : IPacket
    {
        public IReadOnlyDictionary<string, byte[]> Savegame { set; private get; }
        public string Uid { get; set; }
        public MemoryStream SavegameEncoded { private set; get; }
        public SavegamePacket() { }
        public SavegamePacket(IReadOnlyDictionary<string, byte[]> savegame, string uid)
        {
            Savegame = savegame;
            Uid = uid;
        }
        public void Decode(Stream stream)
        {
            int UidLength = stream.ReadByte();
            if (UidLength <= 0 || stream.Length - stream.Position <= UidLength) throw new InvalidDataException("Invalid save header");
            byte[] UidBytes = new byte[UidLength];
            if (stream.Read(UidBytes, 0, UidLength) != UidLength) throw new EndOfStreamException();
            Uid = UTF8Encoding.UTF8.GetString(UidBytes);
            Shapez2Multiplayer.logger.Info?.Log($"Recieved savegame packet with Uid: {Uid}");
            SavegameEncoded = new MemoryStream();
            stream.CopyTo(SavegameEncoded);
            SavegameEncoded.Position = 0;
        }

        public bool Encode(Stream stream)
        {
            var UidBytes = UTF8Encoding.UTF8.GetBytes(Uid);
            if (UidBytes.Length == 0 || UidBytes.Length > 255) throw new InvalidDataException("Invalid save ID");
            stream.WriteByte((byte)UidBytes.Length);
            stream.Write(UidBytes);
            Shapez2Multiplayer.WriteToStream(stream, Savegame);
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            if (MultiplayerCore.Hosting) return;
            Shapez2Multiplayer.logger.Info?.Log($"Attempting to load save due to SavegamePacket with Uid: {Uid}");
            MultiplayerCore.ConnectingDialog?.OnClosed.Unregister(MultiplayerCore.DialogClosed);
            MultiplayerCore.ConnectingDialog?.Close();
            MultiplayerCore.ConnectingDialog = null;
            var session = MultiplayerCore.connectionManager!;
            session.StartSeperateThread();
            Sequence? sequence = Shapez2Multiplayer.MainMenuOrchestratorFadeOut(false);
            if (sequence == null) throw new InvalidOperationException("Could not begin snapshot load");
            sequence.OnComplete(() => LoadSnapshot(session).Forget());
        }

        private async UniTask LoadSnapshot(ShapezConnectionManager session)
        {
            try
            {
                if (session != MultiplayerCore.connectionManager) return;
                IReadOnlyDictionary<Type, IDataSerializer> dataSerializers = Shapez2Multiplayer.MainMenuOrchestratorBackgroundGameOrchestrator.DataSerializers;
                SavegameBlobReader savegameBlobReader = new SaveFileAccessor(Shapez2Multiplayer.MainMenuOrchestratorLogger).ReadFromStream(SavegameEncoded, dataSerializers);
                var load = Shapez2Multiplayer.MainMenuOrchestratorFlowNavigator!.LoadSession(
                    new GameStartOptionsContinueExisting(savegameBlobReader, false, Uid, false));
                Shapez2Multiplayer.MainMenuOrchestratorAnalyticsTracker!.UIMenuContinueExistingGame();
                await load;
                if (session != MultiplayerCore.connectionManager)
                {
                    if (!MultiplayerCore.InLobby && Shapez2Multiplayer.GameSessionOrchestrator != null)
                        await Shapez2Multiplayer.GameFlowNavigator!.LoadMainMenu();
                    return;
                }
                session.StopSeperateThread();
                session.HostDrawer = Shapez2Multiplayer.CreateOtherPlayerEntityPlacementDrawer();
                session.HostBuildingMassSelection = HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDBuildingMassSelection(null);
                session.HostIslandMassSelection = HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDIslandMassSelection(null);
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinAdded.Register(MultiplayerEvents.OnPinAdded);
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.HUDData.Pins.OnPinRemoved.Register(MultiplayerEvents.OnPinRemoved);
                ((IEntityPlacementStateController)Shapez2Multiplayer.EntityPlacementRunner).OnPlacementDataChanged.Register(MultiplayerEvents.OnPlacementDataChanged);
                Shapez2Multiplayer.GameSessionOrchestrator.LocalPlayer.InteractionState.OnStateChanged.Register(MultiplayerEvents.OnPlayerInteractionStateChanged);
                Shapez2Multiplayer.PlayerWaypoints.OnWaypointAdded.Register(MultiplayerEvents.OnWaypointAdded);
                Shapez2Multiplayer.PlayerWaypoints.OnWaypointChanged.Register(MultiplayerEvents.OnWaypointChanged);
                Shapez2Multiplayer.PlayerWaypoints.OnWaypointRemoved.Register(MultiplayerEvents.OnWaypointRemoved);
                session.FinishedConnecting = true;
                foreach (var connection in session.Connections)
                {
                    if (connection.UniversalId != session.UniversalId)
                    {
                        session.PlayersDrawers.Add(connection.UniversalId, Shapez2Multiplayer.CreateOtherPlayerEntityPlacementDrawer());
                        session.PlayersBuildingMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDBuildingMassSelection(connection));
                        session.PlayersIslandMassSelections.Add(connection.UniversalId, HUDMultiplayerMassSelectionsHost.Instance.CreateOtherPlayerHUDIslandMassSelection(connection));
                    }
                }
                session.Send(new FinishedConnectingPacket());
                session.ForceUpdateCursor();
            }
            catch (Exception ex)
            {
                session.StopSeperateThread();
                session.ConnectionManager.Connection.Link.Fail($"Could not load host snapshot: {ex}");
            }
            finally
            {
                SavegameEncoded.Dispose();
            }
        }
    }
}
