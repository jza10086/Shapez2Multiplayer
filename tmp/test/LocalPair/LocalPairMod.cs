using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Game.Core.Modding;
using Game.Core.Serialization;
using UnityEngine;
using MP = Shapez2Multiplayer.Shapez2Multiplayer;
using Net = Shapez2Multiplayer.MultiplayerCore;

namespace LocalPair
{
    // This separate helper is loaded only in the two disposable profiles.
    // The distributed multiplayer mod has no reference to this assembly.
    public sealed class LocalPairMod : IMod
    {
        private GameObject runner;

        public LocalPairMod(Core.Logging.ILogger logger)
        {
            string[] args = Environment.GetCommandLineArgs();
            if (!args.Contains("--disable-store-sdk") || !args.Contains("--mp-loopback")) return;
            string Arg(string key) => args.FirstOrDefault(x => x.StartsWith(key, StringComparison.Ordinal))?.Substring(key.Length);
            string id = Arg("--mp-pair=");
            bool simulate = args.Contains("--mp-loopback-port=7778");
            if (id == null && !simulate) return;
            if (id != null && !Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid pair id");
            var profile = new DirectoryInfo(GameEnvironment.DataPath);
            if (profile.Parent?.Name != "profiles" || (profile.Name != "Host" && profile.Name != "Client"))
                throw new InvalidOperationException("Expected an isolated local test profile");
            string root = profile.Parent.Parent.FullName;
            bool host = profile.Name == "Host";
            runner = new GameObject("LocalPairStarter");
            UnityEngine.Object.DontDestroyOnLoad(runner);
            runner.AddComponent<PairRunner>().Initialize(root, host, id, !host && simulate,
                int.Parse(Arg("--mp-rtt=") ?? "0"), int.Parse(Arg("--mp-loss=") ?? "0"));
        }

        public void Dispose()
        {
            if (runner != null) UnityEngine.Object.Destroy(runner);
        }
    }

    internal sealed class PairRunner : MonoBehaviour
    {
        private LoopbackRelay relay;
        private string root, session;
        private bool host;
        private double start, since, nextReport;
        private Task task;
        private enum State { Manual, Menu, Ready, Loading, Loaded, Hosting, Joining, InGame }
        private State state;
        private static double Now => Time.realtimeSinceStartupAsDouble;
        public void Initialize(string path, bool isHost, string id, bool simulate, int rtt, int loss)
        {
            root = path;
            host = isHost;
            start = Now;
            Application.runInBackground = true;
            if (simulate)
            {
                relay = new LoopbackRelay(rtt, loss);
                Application.quitting += StopRelay;
            }
            if (id == null) return;
            session = Path.Combine(root, "sessions", id);
            if (!Directory.Exists(session)) throw new DirectoryNotFoundException(session);
            Set(State.Menu);
        }

        private void Set(State next)
        {
            state = next;
            since = Now;
            Debug.Log($"LocalPair {(host ? "Host" : "Client")} {state}");
        }

        private void LateUpdate()
        {
            try
            {
                if (relay != null)
                {
                    if (relay.Error != null) throw new IOException("Local relay failed", relay.Error);
                    if (Now >= nextReport) { Debug.Log("LocalPair relay " + relay.Stats); nextReport = Now + 10; }
                }
                if (state == State.Manual || state == State.InGame) return;
                if (Now - start > 240) throw new TimeoutException("Local startup timed out at " + state);
                if (task != null)
                {
                    if (!task.IsCompleted) return;
                    task.GetAwaiter().GetResult();
                    task = null;
                }
                switch (state)
                {
                    case State.Menu:
                        if (MP.MainMenuOrchestratorBackgroundGameOrchestrator != null &&
                            MP.MainMenuOrchestratorFlowNavigator != null) Set(State.Ready);
                        break;
                    case State.Ready:
                        // IsGameInMainMenu is true during camera and skin warm-up.
                        // A fixed delay can unload the scene while that work is running.
                        var menu = MP.MainMenuOrchestratorStateManager;
                        if (!MP.Game.IsGameInMainMenu() || !(menu?.CurrentState is HUDMenuMainState) ||
                            menu.OngoingTransition) break;
                        if (host)
                        {
                            string uid = File.ReadAllText(Path.Combine(root, "uid.txt")).Trim();
                            if (!Guid.TryParse(uid, out _)) throw new InvalidDataException("Invalid test save identifier");
                            var reader = new SaveFileAccessor(MP.MainMenuOrchestratorLogger).Read(
                                Path.Combine(root, "input.spz2"), MP.MainMenuOrchestratorBackgroundGameOrchestrator.DataSerializers);
                            task = MP.MainMenuOrchestratorFlowNavigator.LoadSession(
                                new GameStartOptionsContinueExisting(reader, false, uid));
                            Set(State.Loading);
                        }
                        else if (File.Exists(Path.Combine(session, "ready")))
                        {
                            task = Net.DirectConnect("127.0.0.1");
                            Set(State.Joining);
                        }
                        break;
                    case State.Loading:
                        if (MP.GameSessionOrchestrator != null) Set(State.Loaded);
                        break;
                    case State.Loaded:
                        if (Now - since < 2) break;
                        task = Net.CreateLobby(false, true);
                        Set(State.Hosting);
                        break;
                    case State.Hosting:
                        if (!Net.Hosting) throw new InvalidOperationException("Local ENet host did not start");
                        File.WriteAllText(Path.Combine(session, "ready"), "127.0.0.1");
                        Set(State.InGame);
                        break;
                    case State.Joining:
                        if (Net.connectionManager?.FinishedConnecting == true)
                        {
                            File.WriteAllText(Path.Combine(session, "joined"), MP.MapModel.BuildingCount.ToString());
                            Set(State.InGame);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"LocalPair failed in {state}: {ex}");
                enabled = false;
            }
        }

        private void StopRelay()
        {
            if (relay == null) return;
            Application.quitting -= StopRelay;
            Debug.Log("LocalPair final " + relay.Stats);
            relay.Dispose();
            relay = null;
        }
        private void OnDestroy() => StopRelay();
    }
}
