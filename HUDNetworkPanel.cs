using Core.Localization;
using Game.Core.Simulation;
using Shapez2Multiplayer.Networking;
using Shapez2UILib;
using System;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Shapez2Multiplayer
{
    // Shares the cursor canvas. It never intercepts mouse input over the factory.
    internal sealed class HUDNetworkPanel
    {
        private enum Mode { Compact, Details, Off }
        private static Mode mode;
        private readonly bool chinese;
        private readonly Transform parent;
        private RectTransform? panel;
        private TextMeshProUGUI? label;
        private long nextUpdate;

        public HUDNetworkPanel(Transform parent, ILocalizationResolver localization)
        {
            this.parent = parent;
            chinese = localization.Culture.TwoLetterISOLanguageName == "zh";
        }

        public static void Cycle() => mode = (Mode)(((int)mode + 1) % 3);
        public static string ButtonText(bool chinese) => mode switch
        {
            Mode.Compact => chinese ? "网络 · 精简" : "NET · SMALL",
            Mode.Details => chinese ? "网络 · 详情" : "NET · FULL",
            _ => chinese ? "网络 · 关" : "NET · OFF"
        };

        private void Create()
        {
            var background = new GameObject("Multiplayer network", typeof(RectTransform), typeof(Image));
            background.layer = parent.gameObject.layer;
            panel = (RectTransform)background.transform;
            panel.SetParent(parent, false);
            panel.anchorMin = panel.anchorMax = panel.pivot = Vector2.one;
            panel.anchoredPosition = new Vector2(-92, -98);
            var image = background.GetComponent<Image>();
            image.raycastTarget = false;
            image.color = new Color(0.034f, 0.070f, 0.103f, 0.91f);
            label = UIFactory.AddTextPrimary(panel);
            label.raycastTarget = false;
            label.richText = true;
            label.alignment = TextAlignmentOptions.MidlineLeft;
            label.fontStyle = FontStyles.Normal;
            label.enableAutoSizing = true;
            label.fontSizeMin = 14;
            label.fontSizeMax = 19;
            label.lineSpacing = 8;
            label.color = Color.white;
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = new Vector2(16, 6);
            label.rectTransform.offsetMax = new Vector2(-14, -6);
        }

        public void Update()
        {
            long now = PeerLink.Now;
            if (nextUpdate > now) return;
            nextUpdate = now + 250;
            var client = MultiplayerCore.connectionManager;
            var host = MultiplayerCore.socketManager;
            bool show = mode != Mode.Off && (client?.FinishedConnecting == true || host != null);
            if (!show)
            {
                if (panel != null && panel.gameObject.activeSelf) panel.gameObject.SetActive(false);
                return;
            }

            var peers = host != null ? host.Connected : new[] { client!.ConnectionManager.Connection };
            if (peers.Count == 0)
            {
                if (panel != null) panel.gameObject.SetActive(false);
                return;
            }
            if (panel == null) Create();
            if (!panel!.gameObject.activeSelf) panel.gameObject.SetActive(true);
            bool details = mode == Mode.Details;
            panel.sizeDelta = new Vector2(358, details ? 192 : 46);
            var stats = new NetworkSummary();
            foreach (var peer in peers)
                stats.Add(peer.Ping, peer.Link.Metrics, now, host != null);
            string role = host != null ? (chinese ? $"房主 ×{peers.Count}" : $"HOST ×{peers.Count}")
                : peers.First() is ENetConnection ? "DIRECT" : "STEAM";
            string text = stats.Header(role, chinese);
            if (details)
            {
                int stable = peers.Count(p => p.Link.Stable);
                string preference = stable > 0 && stable < peers.Count
                    ? (chinese ? $"稳定优先 {stable}/{peers.Count}" : $"Stability {stable}/{peers.Count}")
                    : NetworkPreference.Name(stable > 0, chinese);
                text += chinese ? $"\n当前传输  {preference}" : $"\nActive mode  {preference}";
                if (stable > 0 && !NetworkPreference.PreferStable)
                    text += chinese ? "  (对端选择)" : "  (peer)";
                text += stats.Details(chinese, host != null);
                if (client != null)
                {
                    text += chinese
                        ? $"\n待确认 {ActionSync.PendingEdits}    回滚 {ActionSync.Reconciliations}    校正 {client.Factory.Repairs}"
                        : $"\nPending {ActionSync.PendingEdits}    Rebased {ActionSync.Reconciliations}    Fixed {client.Factory.Repairs}";
                    text += client.Factory.Status(chinese, now);
                }
                else
                {
                    text += chinese ? "\n显示各连接最高延迟与丢包" : "\nWorst latency and loss across peers";
                    text += host!.Factory.Status(chinese, now);
                }
            }
            label!.text = text;
        }
    }
}
