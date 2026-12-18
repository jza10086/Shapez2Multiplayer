using Core.Dependency;
using Core.Localization;
using TMPro;
using Shapez2Multiplayer.Networking;
using System.Linq;

namespace Shapez2Multiplayer
{
    public class HUDPlayerEntry : HUDComponent
    {
        public IConnection Connection { get; set; } = null!;
        public TextMeshProUGUI NameText { get; set; } = null!;
        public TextMeshProUGUI PingText { get; set; } = null!;
        public HUDButton? KickButton { get; set; }
        public HUDButton GoToButton { get; set; } = null!;
        [Construct]
        private void Construct()
        {
            if (KickButton != null)
            {
                KickButton.Text = "multiplayer.kick".T();
                KickButton.OnClick.AddListener(() =>
                    MultiplayerCore.socketManager?.Disconnect(Connection, MultiplayerCore.DisconnectReason.Kicked));
            }
            GoToButton.Text = "multiplayer.goto".T();
            GoToButton.OnClick.AddListener(GoToPlayer);
            EntryUpdate();
        }

        private HUDCursor? FindCursor()
        {
            var cursors = HUDMultiplayerCursors.Instance;
            if (cursors == null) return null;
            if (Connection.UniversalId == 0) return cursors.HostCursor;
            return cursors.TryGetCursor(Connection, out var cursor) ? cursor : null;
        }

        // Keep the local zoom and angle. The temporary waypoint stays out of the shared list.
        private void GoToPlayer()
        {
            var cursor = FindCursor();
            var game = Shapez2Multiplayer.GameSessionOrchestrator;
            if (cursor?.CurrentState == null || game == null) return;
            var view = game.Viewport;
            game.HUD.Parts.OfType<HUDWaypoints>().FirstOrDefault()?.JumpToWaypointInternal(new PlayerWaypoint
            {
                UID = System.Guid.NewGuid().ToString("N"),
                Name = Connection.Name,
                PositionX = cursor.WorldPosition.x,
                PositionY = cursor.WorldPosition.z,
                BuildingLayer = cursor.ViewportBuildingLayer ?? view.BuildingLayer,
                IslandLayer = cursor.ViewportIslandLayer ?? view.IslandLayer,
                Zoom = view.Zoom,
                Angle = view.Angle,
                RotationDegrees = view.RotationDegrees
            }, true);
        }
        private void OnEnable()
        {
            InvokeRepeating(nameof(EntryUpdate), 0f, 1f);
        }
        private void OnDisable()
        {
            CancelInvoke();
        }
        public void EntryUpdate()
        {
            if (Connection == null || GoToButton == null) return;
            GoToButton.Interactable = FindCursor()?.CurrentState != null;
            NameText.text = Connection.UniversalId == 0 ? "HOST" : Connection.Name;
            int loss = Connection is InfoConnection info ? info.ProbeLoss : Connection.Link.Metrics.Loss(PeerLink.Now);
            PingText.text = NetworkSummary.PingLabel(Connection.Ping) + "\n" + NetworkSummary.LossLabel(loss);
        }

        public override void OnDispose()
        {
            
        }
    }
}
