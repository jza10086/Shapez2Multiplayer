using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Shapez2Multiplayer;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;
using Semver;
using Game.Core.Coordinates;
using Codec = Shapez2Multiplayer.Encoding;

internal static class Program
{
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    static void Main()
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (string? path in new[] { Environment.GetEnvironmentVariable("SPZ2_PATH"),
                Path.GetDirectoryName(Environment.GetEnvironmentVariable("SPZ2_UILIB")),
                Environment.GetEnvironmentVariable("HARMONY_PATH"), Environment.GetEnvironmentVariable("MONOMOD_PATH"), AppContext.BaseDirectory })
            {
                if (path == null) continue;
                string file = Path.Combine(path, name.Name + ".dll");
                if (File.Exists(file)) return ctx.LoadFromAssemblyPath(Path.GetFullPath(file));
            }
            return null;
        };
        try
        {
            TestFrames();
            TestFanout();
            Loopback();
            GameCodecs();
            DeletionRecords();
            Placements();
            VerifyGameContracts();
            EditHistory();
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    }

    static void TestFrames()
    {
        var wire = new Queue<byte[]>();
        var returnWire = new Queue<byte[]>();
        int refusals = 0;
        var a = new PeerLink((bytes, reliable) =>
        {
            Check(bytes.Length <= PeerLink.MaxFrame, "frame too large");
            if (refusals > 0) { refusals--; return false; }
            wire.Enqueue(bytes);
            return true;
        });
        var b = new PeerLink((bytes, _) => { returnWire.Enqueue(bytes); return true; });
        a.Pump(0);
        b.Pump(0);
        b.Receive(wire.Dequeue(), out _);
        a.Receive(returnWire.Dequeue(), out _);
        var random = new Random(123);
        var originals = new List<byte[]>();
        foreach (int size in new[] { 1, 32767, 32768, 32769, 300 * 1024, 8 * 1024 * 1024, 4 })
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            originals.Add(bytes);
        }
        originals.Add(new byte[8 * 1024 * 1024]);
        foreach (var bytes in originals) Check(a.Enqueue(bytes), "enqueue");
        refusals = 50;
        int received = 0;
        for (int tick = 1; tick <= 2000 && !a.Idle; tick++)
        {
            if (tick % 17 == 0) refusals++;
            a.Pump(tick * 16);
            while (wire.TryDequeue(out var frame))
            {
                byte[]? data = b.Receive(frame, out _);
                if (data != null) Check(data.SequenceEqual(originals[received++]), "message reordered / damaged");
            }
            b.Pump(tick * 16);
            while (returnWire.TryDequeue(out var receipt)) a.Receive(receipt, out _);
        }
        Check(received == originals.Count && a.Idle && b.Idle, "queue did not drain");
        a.Enqueue(new byte[]{1}, true);
        a.Enqueue(new byte[]{2}, true);
        a.Pump(40000);
        var update = wire.Dequeue();
        Check(wire.Count == 0 && b.Receive(update, out bool cursor)![0] == 2 && cursor, "cursor coalescing");
        Check(b.Receive(update, out _) == null, "stale cursor");
        var p1 = PacketExtensions.WithOrigin(new byte[]{0, (byte)Packet.Cursor, 41}, 5);
        var p2 = PacketExtensions.WithOrigin(new byte[]{0, (byte)Packet.Cursor, 42}, 6);
        a.Enqueue(p1, true);
        a.Enqueue(p2, true);
        a.Enqueue(p1, true);
        a.Pump(40001);
        var seen = wire.Select(frame => b.Receive(frame, out _)![^1]).Order().ToArray();
        Check(seen.SequenceEqual(new byte[] {41,42}), "relayed cursors overwrote one another");
        wire.Clear();
        // There is an ACK due at the beginning of every receive-side pump.
        // Advance the virtual clock beyond the stall timeout with no idle tick.
        for (int tick = 0; tick < 90; tick++)
        {
            long now = 41000 + tick * 1000;
            a.Enqueue(new byte[]{1,2});
            a.Pump(now);
            Check(b.Receive(wire.Dequeue(), out _)!.Length == 2, "one-way update failed");
            b.Pump(now);
            Check(b.Failure == null, "healthy receiving peer falsely timed out");
            a.Receive(returnWire.Dequeue(), out _);
        }
        a.Enqueue(new byte[]{1,2,3});
        a.Enqueue(new byte[]{4,5,6});
        a.Pump(131000);
        var first = wire.Dequeue();
        var second = wire.Dequeue();
        try { b.Receive(second, out _); throw new Exception("Sequence gap accepted"); }
        catch (InvalidDataException) { }
        Check(b.Receive(first, out _)![0] == 1 && b.Receive(second, out _)![0] == 4, "bad frame advanced the stream");
        b.Pump(131000);
        a.Receive(returnWire.Dequeue(), out _);
        refusals = 2;
        a.Enqueue(new byte[100]);
        a.Pump(132000);
        a.Pump(192001);
        Check(a.Failure != null && !a.Idle, "stalled queue not surfaced");
        try { b.Receive(new byte[24], out _); throw new Exception("incompatible frame accepted"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS ordered fragmentation, compression, transient coalescing, backpressure, timeout, protocol");
    }

    sealed class FakePeer : IConnection
    {
        public uint Id { get; set; }
        public uint UniversalId => Id;
        public int Ping => 0;
        public PeerLink Link { get; } = new PeerLink((_, _) => true);
        public int Calls;
        public bool Send(byte[] data, Packet type) { Calls++; return Id != 1; }
        public void Close() { }
        public bool Equals(IConnection? other) => ReferenceEquals(other, this);
    }

    sealed class FakeSocket : ISocketManager
    {
        public IReadOnlyCollection<IConnection> Connected { get; set; } = Array.Empty<IConnection>();
        public bool Valid => true;
        public event Action<IConnection> ConnectedEvent { add { } remove { } }
        public event Action<IConnection> DisconnectedEvent { add { } remove { } }
        public event Action<IConnection, byte[]> MessageEvent { add { } remove { } }
        public void Close() { }
        public void Update() { }
    }

    static void TestFanout()
    {
        var peers = Enumerable.Range(1,3).Select(i => new FakePeer { Id = (uint)i }).ToArray();
        new PeerLink((hello, _) => { foreach (var p in peers) p.Link.Receive(hello, out _); return true; }).Pump(0);
        var host = new ShapezSocketManager(new FakeSocket { Connected = peers });
        Check(!host.SendToAll(new UniversalIDPacket(8)) && peers.All(p => p.Calls == 1), "short circuit broadcast");
        host.Connecting.Add(peers[1]);
        host.Clock.Add(1234);
        host.FlushTime();
        Check(peers[0].Calls == 2 && peers[1].Calls == 1 && peers[2].Calls == 2, "simulation before join snapshot");
        host.Clock.Add(21);
        host.Clock.Add(12);
        Check(host.Clock.Take(30) == 30 && host.Clock.Take(30) == 3 && host.Clock.Take(30) == 0, "time credit");
        Console.WriteLine("PASS independent broadcast, join barrier and bounded simulation time");
    }

    static void Loopback()
    {
        Check(ENet.Library.Initialize(), "ENet initialization");
        try
        {
            using var server = new ENet.Host();
            using var client = new ENet.Host();
            var address = new ENet.Address { Port = (ushort)Random.Shared.Next(21000, 38000) };
            address.SetIP("127.0.0.1");
            server.Create(address, 2, 2);
            client.Create();
            var outbound = new ENetConnection(client.Connect(address, 2), true);
            ENetConnection? inbound = null;
            var expected = new byte[1024 * 1024 + 39];
            new Random(552).NextBytes(expected);
            outbound.Send(expected, Packet.PlayerAction);
            bool arrived = false, cursor = false, sentCursor = false;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 12000 && !(arrived && cursor && outbound.Link.Idle))
            {
                foreach (var host in new[]{ server, client })
                {
                    while (host.Service(0, out var evt) > 0)
                    {
                        if (evt.Type == ENet.EventType.Connect && host == server) inbound = new ENetConnection(evt.Peer);
                        if (evt.Type != ENet.EventType.Receive) continue;
                        var link = host == server ? inbound!.Link : outbound.Link;
                        var frame = new byte[evt.Packet.Length];
                        evt.Packet.CopyTo(frame);
                        evt.Packet.Dispose();
                        var message = link.Receive(frame, out var transient);
                        if (message == null) continue;
                        if (transient) cursor = message.SequenceEqual(new byte[] { 11 }) && host == client;
                        else arrived = message.SequenceEqual(expected) && host == server;
                    }
                }
                if (inbound != null && inbound.Link.Ready && outbound.Link.Ready && !sentCursor)
                    sentCursor = inbound.Send(new byte[] { 11 }, Packet.Cursor);
                if (client.PeersCount > 0 || inbound != null) outbound.Link.Pump(clock.ElapsedMilliseconds);
                inbound?.Link.Pump(clock.ElapsedMilliseconds);
                Thread.Sleep(1);
            }
            Check(arrived && cursor && outbound.Link.Idle, "ENet delivery or receipt missing");
            Console.WriteLine("PASS native ENet loopback, two channels, 1 MiB + 39 bytes");
        }
        finally { ENet.Library.Deinitialize(); }
    }

    public class EmptyGameProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "TryGetBuilding") { args![1] = default(BuildingModel); return false; }
            throw new InvalidOperationException("Unexpected lookup " + method);
        }
    }

    static void DeletionRecords()
    {
        var map = DispatchProxy.Create<IMapModel, EmptyGameProxy>();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, true);
        foreach (bool force in new[] {true, false})
        {
            writer.Write(-12); writer.Write(335); writer.Write((short)2);
            writer.Write("belt"); writer.Write(force);
        }
        writer.Write(0x10203040);
        buffer.Position = 0;
        for (int i = 0; i < 2; i++)
        {
            try { Codec.DecodeDeleteBuildingPayload(buffer, map); throw new Exception("Stale delete accepted"); }
            catch (Exception ex) when (ex.GetType().Name == "StaleEditException") { }
        }
        Check(new BinaryReader(buffer).ReadInt32() == 0x10203040, "missing building shifted the next record");
        buffer.SetLength((buffer.Length - 4) / 2 - 1);
        buffer.Position = 0;
        try { Codec.DecodeDeleteBuildingPayload(buffer, map); throw new Exception("Truncated delete accepted"); }
        catch (EndOfStreamException) { }
        Console.WriteLine("PASS consecutive stale deletes, force flag alignment and truncated batch");
    }

    static void Placements()
    {
        var definition = new BuildingDefinition(new BuildingDefinitionId("belt"), DispatchProxy.Create<IBuildingConnectorData, EmptyGameProxy>());
        var transform = new IslandTileTransform(new IslandTileCoordinate(3, -4, 2), GridRotation.RotateCW);
        static IslandId LocalId(uint id) => (IslandId)Activator.CreateInstance(typeof(IslandId),
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new object[] {id}, null)!;
        var oldParent = LocalId(37);
        var origin = new GlobalChunkCoordinate(-104, 767, 1);
        var payload = new PlaceBuildingPayload(oldParent, definition, null, transform, new byte[] {3, 5, 8}, default, false);
        using var buffer = new MemoryStream();
        Codec.Encode(new ModifyBuildingsPayload(new[] {payload, payload}), buffer, id =>
        {
            Check(id.Equals(oldParent), "wrong local parent");
            return origin;
        });
        Codec.Encode(payload, buffer, null);
        buffer.Position = 0;
        IBuildingDefinition Resolve(BuildingDefinitionId id) =>
            id.Equals(definition.Id) ? definition : throw new Exception("definition shifted");
        var restored = Codec.DecodeModifyBuildingsPayload(buffer, position =>
        {
            Check(position.Equals(origin), "parent origin changed");
            return LocalId(91);
        }, Resolve);
        Check(restored.Place.Count == 2 && restored.Place.All(p => p.IslandId.Equals(LocalId(91)) &&
            p.Transform_I.Equals(transform) && p.SerializedState.SequenceEqual(new byte[] {3, 5, 8})), "cross-map placement");
        var child = Codec.DecodePlaceBuildingPayload(buffer, null, Resolve);
        Check(child.IslandId.Equals(default(IslandId)) && child.Transform_I.Equals(transform) && child.Definition == definition &&
            buffer.Position == buffer.Length, "restored island retained deleted parent");
        Console.WriteLine("PASS 1.3 building batch across different island IDs and nested island restoration");
    }

    static void VerifyGameContracts()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static void Verify(Type type, string name, string? arg = null)
        {
            var method = type.GetMethods(all).Single(m => m.Name == name);
            if (arg != null) Check(method.GetParameters().Any(p => p.Name == arg), $"{type}.{name} has no {arg}");
        }
        Verify(typeof(PlayerActionManager), "ExecuteScheduledActions");
        Verify(typeof(PlayerActionManager), "ExecuteActionImmediately_INTERNAL", "action");
        Verify(typeof(PlayerActionManager), "Undo");
        Verify(typeof(PlayerActionManager), "Redo");
        Verify(typeof(ResearchPlayerLevelGoalManager), "TryLevelUp", "goalId");
        Verify(typeof(GameSessionOrchestrator), "StartLogicUpdate", "deltaTicks");
        Verify(typeof(GameSessionOrchestrator), "StartPredictionUpdate", "deltaTicks");
        Verify(typeof(SimulationSpeedManager), "PerformTick", "dt");
        Verify(typeof(HUDWaypoints), "JumpToWaypointInternal", "storePosition");
        Verify(typeof(GameSessionOrchestrator), "TrySaveCurrent");
        Verify(typeof(SavegameSerializer), "SerializeSavegame");
        Console.WriteLine("PASS game hook targets and parameter names");
    }

    static void EditHistory()
    {
        var record = typeof(PeerLink).Assembly.GetType("Shapez2Multiplayer.ActionSync", true)!
            .GetMethod("Record", BindingFlags.Static | BindingFlags.NonPublic)!;
        var undo = new List<IPlayerAction>();
        var redo = new List<IPlayerAction>();
        var map = DispatchProxy.Create<IMapModel, EmptyGameProxy>();
        var action = new ActionModifyBuildings(map, null, default);
        var inverse = new ActionModifyBuildings(map, null, default);
        void Apply(EditKind kind, IPlayerAction edit, IPlayerAction reverse) =>
            record.Invoke(null, new object[] {undo, redo, kind, edit, reverse});
        Apply(EditKind.Edit, action, inverse);
        Check(undo.Single() == inverse && redo.Count == 0, "edit history");
        Apply(EditKind.Undo, inverse, action);
        Check(undo.Count == 0 && redo.Single() == action, "undo history");
        Apply(EditKind.Redo, action, inverse);
        Check(undo.Single() == inverse && redo.Count == 0, "redo history");
        Apply(EditKind.Undo, inverse, action);
        for (int i = 0; i < 101; ++i) Apply(EditKind.Edit, action, inverse);
        Check(undo.Count == 100 && redo.Count == 0, "history limit or stale redo");
        Console.WriteLine("PASS undo, redo, branching and 100-entry history cap");
    }

    static void GameCodecs()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.json")));
        var range = SemVersionRange.Parse(manifest.RootElement.GetProperty("GameVersionSupportRange").GetString()!, SemVersionRangeOptions.Loose);
        Check(range.Contains(SemVersion.Parse("1.3.0-rc1")) && range.Contains(SemVersion.Parse("1.3.0")) &&
            !range.Contains(SemVersion.Parse("1.2.0")), "game range");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
        writer.Write(1); writer.Write("shape"); writer.Write(4294967301L); writer.Write(1234);
        stream.Position = 0;
        var shapes = Codec.DecodeResearchShapeStorageSerializedData(stream);
        Check(shapes.StoredShapes["shape"] == 4294967301L && new BinaryReader(stream).ReadInt32() == 1234, "64-bit amount framing");
        var research = new ResearchManager.SerializedData();
        research.Shapes.StoredShapes.Add("RrRrRrRr", 4294967301L);
        research.PlayerLevel.Level = 42;
        research.PointCurrency.Points = 9;
        research.LinearUpgrades.UpgradeLevels.Add("speed", 6);
        research.PlayerLevelGoals.GoalLevels.Add("goal", 55);
        research.ResearchProgress.UnlockedUpgradeIds.Add("unlocked");
        var snapshot = (SyncResearchManagerPacket)PacketExtensions.Decode(
            PacketExtensions.Encode(new SyncResearchManagerPacket(research))!);
        var data = snapshot.ResearchManagerSerializedData;
        Check(data.Shapes.StoredShapes["RrRrRrRr"] == 4294967301L && data.PlayerLevel.Level == 42 &&
            data.PointCurrency.Points == 9 && data.LinearUpgrades.UpgradeLevels["speed"] == 6 &&
            data.PlayerLevelGoals.GoalLevels["goal"] == 55 && data.ResearchProgress.UnlockedUpgradeIds.Contains("unlocked"),
            "research snapshot misalignment");
        foreach (var group in new[] {"Dependencies", "Conflicts"})
        foreach (var reference in manifest.RootElement.GetProperty(group).EnumerateArray())
        {
            Check(!reference.GetProperty("ModId").GetString()!.Contains("__UILIB_MODID__"), "unresolved manifest ID");
            SemVersionRange.Parse(reference.GetProperty("Version").GetString()!);
        }
        var packet = new PlayerActionPacket { Kind = EditKind.Undo, Request = 41, Origin = 7, Body = new byte[] {1,2,3} };
        var decoded = (PlayerActionPacket)PacketExtensions.Decode(PacketExtensions.Encode(packet)!);
        Check(decoded.Kind == EditKind.Undo && decoded.Origin == 7 && decoded.Request == 41 && decoded.Body.SequenceEqual(packet.Body), "commit");
        foreach (var type in Enum.GetValues<Packet>())
            Check(PacketExtensions.GetFromType(type.GetPacket().GetType()) == type, "packet map " + type);
        Console.WriteLine("PASS game version range, 64-bit inventory, request framing, packet IDs");
    }
}
