using Game.Core.Simulation;
using HarmonyLib;
using Shapez2Multiplayer.Packets;
using System;

namespace Shapez2Multiplayer.Networking
{
    public sealed class SimulationClock
    {
        public long Pending { get; private set; }
        private Ticks step;
        public void Add(long delta) => Pending = checked(Pending + delta);

        public long Take(long maximum)
        {
            long delta = Math.Min(Pending, maximum);
            Pending -= delta;
            return delta;
        }

        // GameSessionOrchestrator finalizes simulation jobs before executing actions.
        // Consume time after this frame's commits and use one delta for all three clocks.
        [HarmonyPatch(typeof(SimulationSpeedManager), nameof(SimulationSpeedManager.PerformTick))]
        private static class SpeedPatch
        {
            static void Prefix(SimulationSpeedManager __instance, ref Ticks dt)
            {
                var client = MultiplayerCore.connectionManager;
                if (client == null || !client.FinishedConnecting || __instance != Shapez2Multiplayer.SimulationSpeed) return;
                var clock = client.Clock;
                clock.step = new Ticks(clock.Take(SimulationConstants.MaxSimulatorIncrement.Value));
                dt = clock.step;
            }
        }

        [HarmonyPatch(typeof(GameSessionOrchestrator), "StartLogicUpdate")]
        private static class LogicPatch
        {
            static void Prefix(GameSessionOrchestrator __instance, ref Ticks deltaTicks)
            {
                if (!MultiplayerCore.InLobby || __instance != Shapez2Multiplayer.GameSessionOrchestrator) return;
                var client = MultiplayerCore.connectionManager;
                if (client != null)
                {
                    if (client.FinishedConnecting) deltaTicks = client.Clock.step;
                    return;
                }
                var host = MultiplayerCore.socketManager;
                if (host == null || host.Connecting.Count != 0 || host.Connected.Count == 0 || deltaTicks.Value <= 0) return;
                host.Clock.Add(deltaTicks.Value);
                if (host.Clock.Pending >= Ticks.TicksPerSecond / 30) host.FlushTime();
            }
        }

        [HarmonyPatch(typeof(GameSessionOrchestrator), "StartPredictionUpdate")]
        private static class PredictionPatch
        {
            static void Prefix(GameSessionOrchestrator __instance, ref Ticks deltaTicks)
            {
                var client = MultiplayerCore.connectionManager;
                if (client != null && client.FinishedConnecting && __instance == Shapez2Multiplayer.GameSessionOrchestrator)
                    deltaTicks = client.Clock.step;
            }
        }
    }
}
