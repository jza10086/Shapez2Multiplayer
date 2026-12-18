using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer;
using Shapez2Multiplayer.Packets;
using Game.Core.Coordinates;
using Codec = Shapez2Multiplayer.Encoding;

// Run with --latency to exercise actual ENet datagrams through a loopback
// relay. The grid models reversible placement without starting Unity.
internal static partial class Program
{
    const int Count = 100;
    static void RunLatency(string[] args)
    {
        Check(ENet.Library.Initialize(), "ENet init");
        try
        {
            var def = new BuildingDefinition(new BuildingDefinitionId("belt"), DispatchProxy.Create<IBuildingConnectorData, EmptyGameProxy>());
            var bodies = new List<byte[]>();
            for (int i = 0; i < Count; i++)
            {
                var transform = new IslandTileTransform(new IslandTileCoordinate((short)(i % 10), (short)(i / 10), 1), GridRotation.RotateCW);
                var p = new PlaceBuildingPayload(default(IslandId), def, null, transform, null, default, false);
                using var buf = new MemoryStream();
                buf.WriteByte(0); // ModifyBuildings
                Codec.Encode(new ModifyBuildingsPayload(new[] { p }), buf, id => new GlobalChunkCoordinate(-10, 22, 0));
                buf.WriteByte(0);
                bodies.Add(buf.ToArray());
            }
            var jobs = new List<Task>();
            int rounds = args.Length > 1 ? int.Parse(args[1]) : 1;
            if (rounds < 1) throw new ArgumentOutOfRangeException(nameof(rounds));
            for (int j = 1; j <= rounds; ++j)
            {
                foreach (int rtt in new[] { 100, 150, 200 })
                    foreach (int perMille in new[] { 0, 5, 10 })
                    {
                        int seed = 90001 + j * 1000 + rtt + perMille;
                        jobs.Add(Task.Factory.StartNew(() => Trial(rtt, perMille, seed, def, bodies, 0), TaskCreationOptions.LongRunning));
                    }
                foreach (int kb in new[] { 256, 1024 })
                {
                    int seed = 70001 + j * 1000 + kb;
                    jobs.Add(Task.Factory.StartNew(() => Trial(200, 10, seed, def, bodies, kb), TaskCreationOptions.LongRunning));
                }
                int uploadSeed = 81001 + j * 1000;
                jobs.Add(Task.Factory.StartNew(() => Trial(200, 10, uploadSeed, def, bodies, 1024, true), TaskCreationOptions.LongRunning));
                Task.WaitAll(jobs.ToArray());
                jobs.Clear();
            }
        }
        finally { ENet.Library.Deinitialize(); }
    }

    static void Trial(int rtt, int perMille, int seed, BuildingDefinition def, List<byte[]> bodies, int kb, bool upload = false)
    {
        string tag = $"rtt={rtt}ms perMille={perMille} kb={kb} upload={(upload ? 1 : 0)} seed={seed}";
        uint firstEdit = upload ? 2u : 1u;
        int drops = 0, datagrams = 0, requests = 0, commits = 0, sent = 0, cursor = 0, steps = 0;
        var clock = Stopwatch.StartNew();
        long bulkAt = -1, bulkMs = -1, start = -1;
        var delays = new List<long>();
        var simulatedGrid = new HashSet<uint>();
        int immediate = 0, peak = 0;
        var submitted = new SubmittedEdits();
        var actions = new List<IPlayerAction>();
        for (int i = 0; i < Count; ++i)
        {
            using var buf = new MemoryStream(bodies[i]);
            Check(buf.ReadByte() == 0, "building action tag");
            var payload = Codec.DecodeModifyBuildingsPayload(buf, _ => default, _ => def);
            actions.Add(new ActionModifyBuildings(null, null, payload));
        }
        var window = new PredictionWindow((packet, local, budget) =>
        {
            int changes = 0, delta = 0;
            if (local == null || !ActionSync.Measure(local, ref changes, ref delta) || changes > budget) return null;
            Check(simulatedGrid.Add(packet.Request), "duplicate prediction");
            return new PredictionWindow.Applied(local, local, changes, delta, new HashSet<GlobalTileCoordinate>());
        }, edit => throw new Exception("unexpected rebase"));

        var when = new long[Count];
        var random = new Random(seed);
        try
        {
            using var server = new ENet.Host();
            using var client = new ENet.Host();
            using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            relay.ReceiveBufferSize = 4 * 1024 * 1024;
            relay.SendBufferSize = 4 * 1024 * 1024;
            relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = Random.Shared.Next(210, 390) * 100 + (kb == 0 ? (rtt - 100) / 5 + perMille / 5 : upload ? 33 : kb == 256 ? 31 : 32);
            var serverEP = new IPEndPoint(IPAddress.Loopback, port);
            IPEndPoint? clientEP = null;
            var a = new ENet.Address { Port = (ushort)port }; a.SetIP("127.0.0.1");
            server.Create(a, 2, 3);
            client.Create();
            var b = new ENet.Address { Port = (ushort)((IPEndPoint)relay.LocalEndPoint!).Port }; b.SetIP("127.0.0.1");
            var remote = new ENetConnection(client.Connect(b, 3), true);
            ENetConnection? host = null;
            bool connected = false;
            var bulk = new byte[kb * 1024];
            new Random(89).NextBytes(bulk);
            var transit = new Queue<(long due, IPEndPoint endpoint, byte[] bytes)>();
            var scratch = new byte[65536];
            long nextFrame = 0, nextCursor = 0, nextStep = 0;
            while (clock.ElapsedMilliseconds < 90000)
            {
                long now = clock.ElapsedMilliseconds;
                while (relay.Poll(0, SelectMode.SelectRead))
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    var n = relay.ReceiveFrom(scratch, ref from);
                    bool fromHost = from.Equals(serverEP);
                    if (!fromHost) clientEP = (IPEndPoint)from;
                    datagrams++;
                    if (random.Next(1000) < perMille) { drops++; continue; }
                    transit.Enqueue((now + rtt / 2, fromHost ? clientEP! : serverEP, scratch.AsSpan(0, n).ToArray()));
                }
                while (transit.TryPeek(out var tx) && tx.due <= now)
                {
                    transit.Dequeue();
                    relay.SendTo(tx.bytes, tx.endpoint);
                }
                if (now < nextFrame) { Thread.Sleep(1); continue; }
                nextFrame = now + 16;
                foreach (var ep in new[] { server, client })
                {
                    while (ep.Service(0, out var evt) > 0)
                    {
                        if (evt.Type == ENet.EventType.Connect)
                        {
                            if (ep == server) host = new ENetConnection(evt.Peer);
                            else connected = true;
                            continue;
                        }
                        if (evt.Type is ENet.EventType.Disconnect or ENet.EventType.Timeout) throw new Exception("ENet " + evt.Type);
                        if (evt.Type != ENet.EventType.Receive) continue;
                        var frame = new byte[evt.Packet.Length];
                        evt.Packet.CopyTo(frame); evt.Packet.Dispose();
                        var link = ep == server ? host!.Link : remote.Link;
                        var data = link.Receive(frame, out var transient);
                        if (data != null) Process(data, transient);
                        while (link.TryTakeNext(out var next)) Process(next, false);
                        void Process(byte[] data, bool transient)
                        {
                            if (transient) { cursor++; return; }
                            if (ep == client && !upload && kb > 0 && bulkMs < 0)
                            {
                                Check(data.SequenceEqual(bulk), "bulk corrupted or out of order");
                                bulkMs = now - bulkAt;
                                return;
                            }
                            var message = PacketExtensions.Decode(data);
                            if (message is SimulationStepPacket) { steps++; return; }
                            var edit = (PlayerActionPacket)message;
                            if (ep == client) submitted.Complete(edit);
                            if (upload && edit.Request == 1)
                            {
                                Check(edit.Body.SequenceEqual(bulk), "upload corrupted");
                                if (ep == server)
                                {
                                    Check(requests == 0, "edit overtook upload");
                                    var stamp = new PlayerActionPacket { Request = 1, Origin = 1, Body = bulk };
                                    var reply = PacketExtensions.Encode(stamp.ReceiptFor(edit)!)!;
                                    Check(reply.Length < 64 && host!.Send(reply, Packet.PlayerAction), "upload echo");
                                }
                                else
                                {
                                    Check(commits == 0 && bulkMs < 0 && data.Length < 64, "upload receipt order or size");
                                    bulkMs = now - bulkAt;
                                }
                                return;
                            }
                            int index = ep == server ? requests : commits;
                            Check(edit.Request == index + firstEdit && edit.Body.SequenceEqual(bodies[index]), "corrupt/duplicate/missing/out-of-order edit");
                            using var stream = new MemoryStream(edit.Body);
                            Check(stream.ReadByte() == 0, "edit tag");
                            var decoded = Codec.DecodeModifyBuildingsPayload(stream, loc =>
                            {
                                Check(loc.Equals(new GlobalChunkCoordinate(-10, 22, 0)), "island changed"); return default;
                            }, id => id.Equals(def.Id) ? def : throw new Exception("definition changed"));
                            Check(decoded.Place.Count == 1 && decoded.Place[0].Transform_I.Position.Equals(new IslandTileCoordinate((short)(index % 10), (short)(index / 10), 1)) && stream.ReadByte() == 0 && stream.Position == stream.Length, "placement changed");
                            if (ep == server)
                            {
                                requests++;
                                var commit = new PlayerActionPacket { Request = edit.Request, Origin = 1, Buildings = requests, Body = bodies[index] };
                                var receipt = commit.ReceiptFor(edit) ?? throw new Exception("missing receipt");
                                Check(host!.Send(PacketExtensions.Encode(receipt)!, Packet.PlayerAction), "commit queue");
                            }
                            else
                            {
                                Check(edit.Origin == 1 && edit.Buildings == index + 1, "wrong host stamp");
                                if (window.Confirm(edit) == null)
                                    Check(simulatedGrid.Add(edit.Request), "missed prediction acknowledgment");
                                Check(simulatedGrid.Count - window.Delta == edit.Buildings, "predictions leaked into host counts");
                                delays.Add(now - when[commits++]);
                            }
                        }
                    }
                }
                if (connected && remote.Link.Ready && host != null && host.Link.Ready && bulkAt < 0)
                {
                    bulkAt = now;
                    start = now; nextCursor = now; nextStep = now;
                    if (upload)
                    {
                        var packet = new PlayerActionPacket { Request = 1, Body = bulk };
                        submitted.Retain(packet);
                        Check(remote.Send(PacketExtensions.Encode(packet)!, Packet.PlayerAction), "bulk upload queue");
                    }
                    else if (kb > 0) Check(host.Send(bulk, Packet.PlayerAction), "bulk queue");
                    else bulkMs = 0;
                }
                if (start >= 0 && sent < Count)
                {
                    if (now >= start + sent * 50)
                    {
                        when[sent] = now;
                        var edit = new PlayerActionPacket { Kind = EditKind.Edit, Request = (uint)sent + firstEdit, Body = bodies[sent] };
                        submitted.Retain(edit);
                        Check(remote.Send(PacketExtensions.Encode(edit)!, Packet.PlayerAction), "request queue");
                        if (window.Predict(edit, actions[sent])) immediate++;
                        peak = Math.Max(peak, window.Delta);
                        sent++;
                    }
                    if (now >= nextCursor)
                    {
                        host!.Send(new byte[] { 0, (byte)Packet.Cursor, 3 }, Packet.Cursor);
                        remote.Send(new byte[] { 0, (byte)Packet.Cursor, 4 }, Packet.Cursor);
                        nextCursor += 100;
                    }
                    if (now >= nextStep)
                    {
                        host!.Send(PacketExtensions.Encode(new SimulationStepPacket { TicksElapsed = 1 })!, Packet.SimulationStep);
                        nextStep += 34;
                    }
                }
                if (connected) remote.Link.Pump(now);
                host?.Link.Pump(now);
                if (remote.Link.Failure != null || host?.Link.Failure != null) throw new Exception(remote.Link.Failure ?? host?.Link.Failure);
                client.Flush(); server.Flush();
                if (commits == Count && requests == Count && remote.Link.Idle && host!.Link.Idle)
                {
                    Check(bulkMs >= 0 && simulatedGrid.Count == Count && !window.Active && window.Delta == 0, "final grid");
                    Check(immediate == Count, "prediction window exhausted");
                    delays.Sort();
                    Console.WriteLine($"PASS {tag} bulkMs={bulkMs} requests={requests} commits={commits} editMedianMs={delays[49]} editP95Ms={delays[94]} editMaxMs={delays[99]} immediate={immediate} peak={peak} dropped={drops}/{datagrams} cursor={cursor} steps={steps} elapsedMs={now}");
                    return;
                }
            }
            throw new Exception("90s cap");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL {tag} bulkMs={bulkMs} immediate={immediate} peak={peak} sent={sent} requests={requests} commits={commits} dropped={drops}/{datagrams} elapsedMs={clock.ElapsedMilliseconds} {ex}");
            Environment.ExitCode = 1;
        }
    }
}
