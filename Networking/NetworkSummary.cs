using Game.Core.Simulation;
using System;

namespace Shapez2Multiplayer.Networking
{
    // Aggregate throughputs, but report the worst peer for quality metrics.
    internal sealed class NetworkSummary
    {
        private int ping = -1, loss = -1;
        private double jitter = -1;
        private long up, down, backlog = -1;
        private bool stale;

        public void Add(int pingMs, LinkMetrics metrics, long now, bool host)
        {
            ping = Math.Max(ping, pingMs);
            loss = Math.Max(loss, metrics.Loss(now));
            up += metrics.SendBytesPerSecond;
            down += metrics.ReceiveBytesPerSecond;
            if (!metrics.Fresh(now))
            {
                stale = true;
                return;
            }
            jitter = Math.Max(jitter, metrics.JitterMs);
            if (metrics.SimulationTicks < 0 || metrics.RemoteTicks < 0) return;
            long delta = metrics.RemoteTicks - metrics.SimulationTicks;
            backlog = Math.Max(backlog, Math.Max(0, host ? -delta : delta));
        }

        public static string LossLabel(int permille) => permille < 0 ? "--" : $"{permille / 10.0:0.0}%";
        public static string PingLabel(int ms) => ms < 0 ? "--" : $"{ms} ms";

        public string Header(string role, bool zh)
        {
            string color = stale || ping < 0 || loss < 0 ? "AEBAC7" :
                ping > 300 || loss > 30 ? "FF847A" : ping > 200 || loss > 10 ? "FFD27C" : "75E2BF";
            return $"<color=#{color}><b>{role}</b></color><pos=35%>{PingLabel(ping)}<pos=63%>" +
                (zh ? "丢包 " : "Loss ") + LossLabel(stale ? -1 : loss);
        }

        public string Details(bool zh, bool host)
        {
            string variation = stale || jitter < 0 ? "--" : $"{jitter:0} ms";
            string lag = stale || backlog < 0 ? "--" : $"{1000.0 * backlog / Ticks.TicksPerSecond:0} ms";
            string queue = zh ? (host ? "最大积压" : "仿真积压") : (host ? "Max lag" : "Sim lag");
            return "\n" + (zh ? "抖动 " : "Jitter ") + variation + "<pos=50%>" + queue + " " + lag +
                "\n" + (zh ? "上行 " : "Up ") + $"{up / 1024.0:0.0} KiB/s<pos=50%>" +
                (zh ? "下行 " : "Down ") + $"{down / 1024.0:0.0} KiB/s";
        }
    }
}
