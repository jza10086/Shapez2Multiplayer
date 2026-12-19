using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace LocalPair
{
    // One ENet client and one host, both on this machine. Only application
    // arguments select the impairment, never a datagram from the network.
    internal sealed class LoopbackRelay : IDisposable
    {
        private readonly Thread worker;
        private readonly Socket socket;
        private readonly int delay, loss;
        private volatile bool stopping;
        private volatile Exception error;
        private long received, dropped, bytes;

        public Exception Error => error;
        public string Stats => $"rtt={delay*2}ms loss={loss}/1000 datagrams={Interlocked.Read(ref received)} " +
            $"dropped={Interlocked.Read(ref dropped)} bytes={Interlocked.Read(ref bytes)}";

        public LoopbackRelay(int rtt, int perMille)
        {
            if (rtt < 0 || rtt > 500 || rtt % 2 != 0 || perMille < 0 || perMille > 50)
                throw new ArgumentOutOfRangeException("Local simulation requires an even 0-500 ms RTT and 0-50 permille loss");
            delay = rtt / 2;
            loss = perMille;
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.ReceiveBufferSize = 4*1024*1024;
                socket.SendBufferSize = 4*1024*1024;
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 7778));
                worker = new Thread(Run) { IsBackground = true, Name = "shapez local delay" };
                worker.Start();
            }
            catch { socket.Dispose(); throw; }
        }

        private void Run()
        {
            var watch = Stopwatch.StartNew();
            var random = new Random(23157);
            var queue = new Queue<(long due, byte[] data, IPEndPoint target)>();
            var host = new IPEndPoint(IPAddress.Loopback, 7777);
            IPEndPoint client = null;
            var buffer = new byte[65536];
            int pending = 0;
            try
            {
                while (!stopping)
                {
                    if (socket.Poll(1000, SelectMode.SelectRead))
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Loopback, 0);
                        int size = socket.ReceiveFrom(buffer, ref from);
                        var origin = (IPEndPoint)from;
                        if (!origin.Address.Equals(IPAddress.Loopback)) continue;
                        if (!origin.Equals(host)) client ??= origin;
                        if (client == null || (!origin.Equals(client) && !origin.Equals(host))) continue;
                        Interlocked.Increment(ref received);
                        Interlocked.Add(ref bytes, size);
                        if (random.Next(1000) < loss) Interlocked.Increment(ref dropped);
                        else
                        {
                            if (pending + size > 16*1024*1024 || queue.Count >= 16384)
                                throw new InvalidOperationException("Local delay queue is full");
                            queue.Enqueue((watch.ElapsedMilliseconds + delay, buffer.AsSpan(0, size).ToArray(),
                                origin.Equals(host) ? client : host));
                            pending += size;
                        }
                    }
                    while (queue.Count > 0 && queue.Peek().due <= watch.ElapsedMilliseconds)
                    {
                        var packet = queue.Dequeue();
                        socket.SendTo(packet.data, packet.target);
                        pending -= packet.data.Length;
                    }
                }
            }
            catch (Exception ex) { if (!stopping) error = ex; }
        }

        public void Dispose()
        {
            stopping = true;
            socket.Dispose();
            worker.Join(1000);
        }
    }
}
