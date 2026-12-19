using Game.Core.Simulation;
using Game.Core.Map.Simulation.Clustering;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Shapez2Multiplayer.Packets;
using System;

namespace Shapez2Multiplayer.Networking
{
    public sealed class SimulationClock
    {
        public long Pending { get; private set; }
        public long FinishedAt { get; private set; } = -1;
        public bool BoundaryPending { get; private set; }
        private bool alignStep;
        private Ticks step;
        private static readonly ISimulationUpdateStrategy alignClusters = new ProcessingPrepareSaveStrategy();

        public void Finished(long ticks)
        {
            FinishedAt = ticks;
            alignStep = false;
        }

        public void Advance(long ticks, long checkpoint)
        {
            if (BoundaryPending) throw new InvalidOperationException("Simulation step crossed a checkpoint");
            Add(ticks);
            if (checkpoint < 0) return;
            // Small differences can arise on the frame that a join completes.
            // Never rewind a live factory or jump arbitrarily far forward.
            if (FinishedAt < 0 || Math.Abs(checkpoint - FinishedAt - Pending) > Ticks.TicksPerSecond)
                throw new MapDivergenceException("Factory clocks differ by more than a second");
            Pending = Math.Max(0, checkpoint - FinishedAt);
            BoundaryPending = Pending > 0;
        }

        public void Add(long delta) => Pending = checked(Pending + delta);

        public long Take(long maximum)
        {
            long delta = Math.Min(Pending, maximum);
            Pending -= delta;
            alignStep = BoundaryPending && Pending == 0;
            if (alignStep) BoundaryPending = false;
            return delta;
        }

        // Divide only time already granted by the host. A checkpoint or the
        // next command closes the interval, so use whole frames to land on it.
        internal long TakeForFrame(long frame, long maximum, bool stable, bool commandWaiting, long queuedTime = 0)
        {
            if (Pending == 0 || frame <= 0) return Take(maximum);
            frame = Math.Min(frame, maximum);
            long target = Ticks.TicksPerSecond / (stable ? 16 : 32) + frame / 2;
            // Include time queued *behind* edits when measuring delay. During
            // continuous placement the current interval alone can stay short
            // even while a lost packet has left hundreds of ms in the FIFO.
            long error = Pending + queuedTime - target;
            if (BoundaryPending || commandWaiting)
            {
                long minimumFrames = (Pending + maximum - 1) / maximum;
                // Round a half-frame down. Otherwise a 50 ms interval that
                // started as two 25 ms steps at 60 Hz grows back to three.
                long frames = (Pending + (frame - 1) / 2) / frame;
                if (error > Ticks.TicksPerSecond / 40) frames -= Math.Max(1, error / (frame * 3));
                return Take(Pending / Math.Max(minimumFrames, frames));
            }
            if (error > Ticks.TicksPerSecond / 6) return Take(maximum);
            // Ignore ordinary variation within one 30 Hz delivery interval.
            // Close a larger gap gradually instead of alternating 0 / 33 ms.
            long tolerance = Ticks.TicksPerSecond / 80;
            long correction = (error - Math.Clamp(error, -tolerance, tolerance)) / 6;
            return Take(Math.Min(maximum, frame + Math.Clamp(correction, -frame / 6, frame / 4)));
        }

        // Both normal and parallel updates use the game's own prepare-save
        // scheduling policy for one frame. It updates distant clusters to the
        // same end time without invoking a save or advancing extra ticks.
        [HarmonyPatch]
        private static class AlignmentPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Simulator), nameof(Simulator.SynchronousUpdate));
                yield return AccessTools.Method(typeof(Simulator), nameof(Simulator.StartAsynchronousUpdate));
            }

            private static void Prefix(Simulator __instance, Ticks deltaTicks, ref ISimulationUpdateStrategy strategy)
            {
                var clock = MultiplayerCore.connectionManager?.Clock ?? MultiplayerCore.socketManager?.Clock;
                if (clock == null || !clock.alignStep || deltaTicks.Value <= 0 ||
                    __instance != Shapez2Multiplayer.GameSessionOrchestrator?.Simulator) return;
                strategy = alignClusters;
            }
        }

        // Consume time after this frame's commits and use one delta for all three clocks.
        [HarmonyPatch(typeof(SimulationSpeedManager), nameof(SimulationSpeedManager.PerformTick))]
        private static class SpeedPatch
        {
            static void Prefix(SimulationSpeedManager __instance, ref Ticks dt)
            {
                var client = MultiplayerCore.connectionManager;
                if (!MultiplayerCore.InLobby || __instance != Shapez2Multiplayer.SimulationSpeed) return;
                if (client == null)
                {
                    if (MultiplayerCore.socketManager?.Connecting.Count > 0) dt = Ticks.Zero;
                    return;
                }
                if (!client.FinishedConnecting) { dt = Ticks.Zero; return; }
                var clock = client.Clock;
                clock.step = new Ticks(clock.TakeForFrame(dt.Value, SimulationConstants.MaxSimulatorIncrement.Value,
                    client.ConnectionManager.Connection.Link.Stable, client.CommandWaiting, client.QueuedTime));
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
                    deltaTicks = client.FinishedConnecting ? client.Clock.step : Ticks.Zero;
                    return;
                }
                var host = MultiplayerCore.socketManager;
                if (host == null) return;
                if (host.Connecting.Count != 0) { deltaTicks = Ticks.Zero; return; }
                if (deltaTicks.Value <= 0 || host.Connected.Count == 0) return;
                host.Clock.Add(deltaTicks.Value);
                long end = __instance.Simulator.SimulationTime.Value + deltaTicks.Value;
                if (host.Factory.BeginStep(host, end, PeerLink.Now))
                {
                    host.FlushTime(end);
                    host.Clock.alignStep = true;
                }
                else if (host.Clock.Pending >= Ticks.TicksPerSecond / 32) host.FlushTime();
            }
        }

        [HarmonyPatch(typeof(GameSessionOrchestrator), "StartPredictionUpdate")]
        private static class PredictionPatch
        {
            static void Prefix(GameSessionOrchestrator __instance, ref Ticks deltaTicks)
            {
                var client = MultiplayerCore.connectionManager;
                if (!MultiplayerCore.InLobby || __instance != Shapez2Multiplayer.GameSessionOrchestrator) return;
                if (client != null) deltaTicks = client.FinishedConnecting ? client.Clock.step : Ticks.Zero;
                else if (MultiplayerCore.socketManager?.Connecting.Count > 0) deltaTicks = Ticks.Zero;
            }
        }
    }
}
