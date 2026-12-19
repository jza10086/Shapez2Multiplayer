using Core.Dependency;
using Core.Localization;
using Shapez2Multiplayer.Networking;
using Shapez2UILib;
using Steamworks;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Shapez2Multiplayer
{
    public class HUDMultiplayerPausePanel : HUDComponent
    {
        public static HUDMultiplayerPausePanel? instance;
        public static List<HUDPlayerEntry> Entries = new List<HUDPlayerEntry>();
        [Construct]
        private void Construct(IDependencyResolver DependencyResolver, ILocalizationResolver localization)
        {
            HostButton = transform.GetChild(1).GetComponent<HUDButton>();
            HostButton.OnClick.AddListener(new UnityAction(ToggleHosting));
            bool chinese = localization.Culture.TwoLetterISOLanguageName == "zh";
            var preference = transform.Find("NetworkMode").GetComponent<HUDButton>();
            void UpdateMode() => preference.Text = new RawText((chinese ? "传输模式  " : "Network mode  ") +
                NetworkPreference.Name(NetworkPreference.PreferStable, chinese));
            UpdateMode();
            preference.OnClick.AddListener(() =>
            {
                NetworkPreference.PreferStable = !NetworkPreference.PreferStable;
                UpdateMode();
            });
            var network = transform.Find("NetworkDisplay").GetComponent<HUDButton>();
            void UpdateLabel() => network.Text = new RawText(HUDNetworkPanel.ButtonText(chinese));
            UpdateLabel();
            network.OnClick.AddListener(() =>
            {
                HUDNetworkPanel.Cycle();
                UpdateLabel();
            });
            InviteButton = transform.GetChild(2).GetComponent<HUDButton>();
            InviteButton.Text = "multiplayer.invite".T();
            InviteButton.OnClick.AddListener(InviteFriends);
            ReportIssueButton = transform.GetChild(3).GetComponent<HUDButton>();
            ReportIssueButton.Text = "multiplayer.github".T();
            ReportIssueButton.OnClick.AddListener(ReportIssue);
            //HostButton.transform.GetChild(0).GetComponent<Image>().sprite = Shapez2Multiplayer.HUDButtonBase;
            UIScrollContainer = transform.GetChild(4).GetComponent<HUDScrollContainer>();
            ScrollRect = UIScrollContainer.GetComponent<ScrollRect>();
            instance = this;
            if (MultiplayerCore.Client)
            {
                AddPlayer(MultiplayerCore.connectionManager!.ConnectionManager.Connection);
                foreach (var connection in MultiplayerCore.connectionManager.Connections)
                {
                    AddPlayer(connection);
                }
            }
        }
        public static void InviteFriends()
        {
            if (MultiplayerCore.Lobby.HasValue) SteamFriends.OpenGameInviteOverlay(MultiplayerCore.Lobby.Value.Id);
        }
        public static void ReportIssue()
        {
            Application.OpenURL("https://github.com/jza10086/Shapez2Multiplayer");
        }
        public void AddPlayer(IConnection connection)
        {
            if (MultiplayerCore.connectionManager?.UniversalId == connection.UniversalId) return;
            GameObject PlayerObject = new GameObject(connection.Name);
            HUDPlayerEntry playerEntry = PlayerObject.AddComponent<HUDPlayerEntry>();
            playerEntry.Connection = connection;
            PlayerObject.transform.SetParent(ScrollRect.content);
            PlayerObject.transform.localScale = Vector3.one;
            PlayerObject.layer = LayerMask.NameToLayer("UI");
            RectTransform RectTransform = PlayerObject.AddComponent<RectTransform>();
            GameObject panel = UIFactory.AddPanel(PlayerObject.transform, playerEntry);
            TextMeshProUGUI NameText = UIFactory.AddTextPrimary(PlayerObject.transform);
            NameText.gameObject.name = "NameText";
            NameText.transform.SetParent(PlayerObject.transform);
            NameText.fontStyle = FontStyles.Normal;
            RectTransform NameTextRect = NameText.GetComponent<RectTransform>();
            NameTextRect.anchorMin = Vector2.zero;
            NameTextRect.anchorMax = new Vector2(0.4f, 1);
            NameTextRect.offsetMin = new Vector2(20, 20);
            NameTextRect.offsetMax = new Vector2(-20, -20);
            playerEntry.NameText = NameText;
            LayoutElement layoutElement = PlayerObject.AddComponent<LayoutElement>();
            layoutElement.minHeight = 80;

            TextMeshProUGUI PingText = UIFactory.AddTextPrimary(PlayerObject.transform);
            PingText.gameObject.name = "PingText";
            PingText.transform.SetParent(PlayerObject.transform);
            RectTransform PingTextRect = PingText.GetComponent<RectTransform>();
            PingTextRect.anchorMin = new Vector2(0.4f, 0);
            PingTextRect.anchorMax = new Vector2(0.56f, 1);
            PingTextRect.offsetMin = new Vector2(1, 5);
            PingTextRect.offsetMax = new Vector2(-1, -5);
            PingText.alignment = TextAlignmentOptions.Center;
            PingText.enableAutoSizing = true;
            PingText.fontSizeMin = 11;
            PingText.fontSizeMax = 18;
            playerEntry.PingText = PingText;

            HUDButton AddAction(string name, float left, float right)
            {
                var button = UIFactory.AddButton(PlayerObject.transform, playerEntry);
                button.name = name;
                var rect = button.GetComponent<RectTransform>();
                rect.anchorMin = new Vector2(left, 0);
                rect.anchorMax = new Vector2(right, 1);
                rect.offsetMin = new Vector2(3, 14);
                rect.offsetMax = new Vector2(-3, -14);
                return button;
            }
            playerEntry.GoToButton = AddAction("GoToButton", 0.56f, MultiplayerCore.Hosting ? 0.78f : 1f);
            if (MultiplayerCore.Hosting) playerEntry.KickButton = AddAction("KickButton", 0.78f, 1f);
            this.GetDependencyResolver().Inject(playerEntry);
            Entries.Add(playerEntry);
        }
        public void RemovePlayer(IConnection connection)
        {
            foreach (var entry in Entries)
            {
                if (entry.Connection.Equals(connection))
                {
                    entry.Dispose();
                    GameObject.Destroy(entry.gameObject);
                    Entries.Remove(entry);
                    return;
                }
            }
        }
        public void ClearPlayers()
        {
            foreach (var entry in Entries)
            {
                entry.Dispose();
                GameObject.Destroy(entry.gameObject);
            }
            Entries.Clear();
        }
        public override void OnDispose()
        {
            Entries.Clear();
            instance = null;
        }
        public override void OnUpdate(InputDownstreamContext context)
        {
            HostButton.Interactable = !MultiplayerCore.InLobby || MultiplayerCore.Hosting || MultiplayerCore.CanRefresh;
            HostButton.Text = MultiplayerCore.Client ? "multiplayer.resync".T() : MultiplayerCore.Hosting ? "multiplayer.stophosting".T() : "multiplayer.host".T();
            InviteButton.Interactable = MultiplayerCore.Lobby.HasValue;
        }
        public void ToggleHosting()
        {
            if (MultiplayerCore.InLobby && !MultiplayerCore.Hosting)
            {
                if (MultiplayerCore.CanRefresh) MultiplayerCore.connectionManager!.RefreshRequested = true;
                return;
            }
            if (MultiplayerCore.Hosting)
            {
                MultiplayerCore.Disconnect();
            } else
            {
                MultiplayerCore.CreateLobby();
            }
        }
        private HUDButton HostButton;
        private HUDButton InviteButton;
        private HUDButton ReportIssueButton;
        private HUDScrollContainer UIScrollContainer;
        private ScrollRect ScrollRect;
    }
}
