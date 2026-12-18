using Game.Core.Coordinates;
using Game.Core.Map.Simulation.Clustering;
using Shapez2Multiplayer.Packets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Shapez2Multiplayer.Networking
{
    // One session owns the scan cursor. No references to game objects survive
    // a frame, a join or a reload. Only the host originates checkpoints.
    internal sealed class FactorySync
    {
        private const long IntervalMs = 1200;
        private long next, scheduled = -1, lastTime = -1, lastUpdate = -1, nextWarning;
        private int clusterCursor, nodeCursor, channelCursor;
        private bool resumeFirst;
        private readonly Queue<GlobalTileCoordinate> priority = new Queue<GlobalTileCoordinate>();
        private readonly HashSet<GlobalTileCoordinate> queued = new HashSet<GlobalTileCoordinate>();
        public long Repairs { get; private set; }
        public long Units { get; private set; }
        public long Skipped { get; private set; }
        public long Checkpoints { get; private set; }

        public string Status(bool zh, long now)
        {
            string age = lastUpdate < 0 ? "--" : $"{(now - lastUpdate) / 1000.0:0.0}s";
            return zh ? $"\n状态组 {Units}    跳过 {Skipped}    上次 {age}"
                      : $"\nUnits {Units}    Skipped {Skipped}    Last {age}";
        }

        public void Prioritize(GlobalTileCoordinate tile)
        {
            if (priority.Count < 256 && queued.Add(tile)) priority.Enqueue(tile);
        }

        public bool BeginStep(ShapezSocketManager host, long end, long now)
        {
            if (now < next || scheduled >= 0) return false;
            if (!host.Connected.Any(peer => peer.Link.CanCheckpoint)) return false;
            scheduled = end;
            next = now + IntervalMs;
            return true;
        }

        public void FinishStep(ShapezSocketManager host, GameSessionOrchestrator game, long time)
        {
            if (scheduled < 0) return;
            long target = scheduled;
            scheduled = -1;
            if (time != target || host.Connecting.Count != 0 || !host.Connected.Any(p => p.Link.CanCheckpoint)) return;
            try
            {
                var packet = Capture(new FactoryWorld(game), time, PeerLink.Now + 4);
                if (packet.Samples.Count == 0) return;
                byte[] bytes = PacketExtensions.Encode(packet)!;
                bool delivered = false;
                foreach (var peer in host.Connected)
                    if (peer.Link.CanCheckpoint && peer.Send(bytes, Packet.FactoryState)) delivered = true;
                if (delivered)
                {
                    Units += packet.Samples.Count;
                    Checkpoints++;
                    lastUpdate = PeerLink.Now;
                }
            }
            catch (Exception ex) { Skip("capture", ex); }
        }

        // Scan connected simulations in their game update order. Stop at a
        // bounded work/byte budget and resume in the next checkpoint. Never
        // keep an enumerator across map edits or mutate the layout here.
        private IEnumerable<ISimulationNode> Scan(ISimulationGraph graph)
        {
            int cluster = 0, examined = 0;
            if (clusterCursor >= graph.Clusters.Count) clusterCursor = nodeCursor = 0;
            foreach (var group in graph.Clusters)
            {
                if (cluster++ < clusterCursor) continue;
                var nodes = group.SimulationsInUpdateOrder;
                while (nodeCursor < nodes.Count)
                {
                    var node = nodes[nodeCursor++];
                    if (node != null) yield return node;
                    if (++examined >= 1024) yield break;
                }
                clusterCursor = cluster;
                nodeCursor = 0;
            }
            clusterCursor = nodeCursor = 0;
        }

        internal FactoryStatePacket Capture(FactoryWorld world, long time, long deadline = long.MaxValue)
        {
            var codec = world.Codec;
            var result = new FactoryStatePacket { Time = time };
            var seen = new HashSet<UnitKey>();
            var visited = new HashSet<ISimulationNode>();
            var graph = world.Graph;
            if (graph.IsUpdating || graph.SimulationTime.Value != time)
                throw new InvalidOperationException("Factory jobs still active");

            bool Add(FactoryUnit? unit)
            {
                if (unit == null || !seen.Add(unit.Key)) return true;
                var sample = codec.Capture(unit);
                if (result.TryAdd(sample)) return true;
                if (FactoryStatePacket.FitsAlone(sample))
                {
                    seen.Remove(unit.Key);
                    return false;
                }
                Skipped++;
                return true;
            }

            bool Visit(ISimulationNode node)
            {
                if (!visited.Add(node) || node.Cluster.ClusterTime.Value != time) return true;
                try
                {
                    if (Add(FactoryWorld.FromNode(node))) return true;
                    // If the priority pass was full, the main scan must still
                    // see this node and reserve its retry in a fresh packet.
                    visited.Remove(node);
                    return false;
                }
                catch (Exception ex) { Skip(node.Simulation.GetType().Name, ex); return true; }
            }

            // A large path may only fit in an empty packet. Let it go first
            // once instead of repeatedly filling its space with priority data.
            if (!resumeFirst)
            {
                // Global signals do not have building coordinates. Rotate the
                // dynamic channels separately, leaving static channels untouched.
                var channels = world.Channels.DynamicChannels;
                if (channelCursor >= channels.Count) channelCursor = 0;
                foreach (var channel in channels.Skip(channelCursor).Take(8))
                {
                    channelCursor++;
                    try { Add(new ChannelUnit(channel.Key.Uid, channel.Value.State)); }
                    catch (Exception ex) { Skip("signal channel", ex); }
                }

                // Recently edited tiles and adjacent machines get a head start.
                // Reserve most of the scan for the rest of the factory.
                for (int i = 0; i < 16 && priority.Count > 0 && result.Samples.Count < 64 && PeerLink.Now < deadline; ++i)
                {
                    var tile = priority.Dequeue();
                    queued.Remove(tile);
                    foreach (var position in Neighbors(tile))
                    {
                        if (world.Simulator.TryFindTileSimulation(position, out var simulation) &&
                            graph.TryGetNode(simulation, out var node) && !Visit(node)) break;
                    }
                }
            }
            resumeFirst = false;

            foreach (var node in Scan(graph))
            {
                if (!Visit(node))
                {
                    // This unit fits a fresh packet. Retry it before later units.
                    resumeFirst = true;
                    nodeCursor--;
                    break;
                }
                if (result.Samples.Count >= FactoryStatePacket.MaxUnits || PeerLink.Now >= deadline) break;
            }
            return result;
        }

        private static IEnumerable<GlobalTileCoordinate> Neighbors(GlobalTileCoordinate tile)
        {
            yield return tile;
            yield return new GlobalTileCoordinate(tile.x + 1, tile.y, tile.z);
            yield return new GlobalTileCoordinate(tile.x - 1, tile.y, tile.z);
            yield return new GlobalTileCoordinate(tile.x, tile.y + 1, tile.z);
            yield return new GlobalTileCoordinate(tile.x, tile.y - 1, tile.z);
        }

        public void Apply(FactoryStatePacket packet, FactoryWorld world, long time)
        {
            if (packet.Time != time || time <= lastTime || world.Graph.IsUpdating || world.Graph.SimulationTime.Value != time)
            {
                Skipped += packet.Samples.Count;
                return;
            }
            lastTime = time;
            var codec = world.Codec;
            var predicted = ActionSync.PredictedTiles();
            foreach (var sample in packet.Samples)
            {
                try
                {
                    var target = world.Locate(sample.Key, time);
                    var result = target == null ? RepairResult.Skipped : codec.Repair(target, sample, predicted);
                    if (result == RepairResult.Skipped) Skipped++;
                    else
                    {
                        Units++;
                        if (result == RepairResult.Repaired) Repairs++;
                    }
                }
                catch (MapDivergenceException) { throw; }
                catch (Exception ex) { Skip(sample.Key.ToString(), ex); }
            }
            Checkpoints++;
            lastUpdate = PeerLink.Now;
        }

        private void Skip(string context, Exception ex)
        {
            Skipped++;
            long now = PeerLink.Now;
            if (now < nextWarning) return;
            nextWarning = now + 5000;
            Shapez2Multiplayer.logger.Warning?.Log($"Skipped factory state for {context}: {ex}");
        }
    }
}
