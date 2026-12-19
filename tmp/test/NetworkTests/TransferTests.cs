using Game.Core.Simulation;
using Shapez2Multiplayer;
using Game.Core.Research;
using Shapez2Multiplayer.Networking;
using Shapez2Multiplayer.Packets;

internal static partial class Program
{
    static void TransferTests()
    {
        try
        {
            GoalCoalescing();
            CompactEdits();
            MixedFrames();
            ProbeModes();
            InFlightSwitch();
            EditBacklog();
            foreach (bool stable in new[] { false, true })
                foreach (int hz in new[] { 30, 60, 120, 144 }) FramePacing(hz, stable);
        }
        finally { NetworkPreference.PreferStable = false; }
    }

    sealed class FakeClient : IConnectionManager
    {
        public IConnection Connection { get; } = new FakePeer();
        public bool Connected => true;
        public event Action ConnectedEvent { add { } remove { } }
        public event Action<MultiplayerCore.DisconnectReason> DisconnectedEvent { add { } remove { } }
        public event Action<byte[]> MessageEvent { add { } remove { } }
        public void Close() { }
        public void Update() { }
    }

    static void GoalCoalescing()
    {
        var manager = new FakeClient();
        var client = new ShapezConnectionManager(manager) { FinishedConnecting = true };
        var first = new PlayerLevelGoalId("first");
        var second = new PlayerLevelGoalId("second");
        for (int i = 0; i < 100; i++) client.RequestGoal(first, 9);
        client.RequestGoal(first, 10);
        client.RequestGoal(second, 9);
        Check(((FakePeer)manager.Connection).Calls == 3, "pending goal should only suppress same goal and level");
        var reconnect = new ShapezConnectionManager(manager) { FinishedConnecting = true };
        reconnect.RequestGoal(first, 9);
        Check(((FakePeer)manager.Connection).Calls == 4, "goal cooldown survived reconnection");
        Console.WriteLine("PASS repeated research attempts, next level, independent goal and new session");
    }

    static void CompactEdits()
    {
        foreach (var kind in Enum.GetValues<EditKind>())
        foreach (int flags in Enumerable.Range(0, 32))
        {
            var edit = new PlayerActionPacket
            {
                Kind = kind, Origin = (flags & 1) != 0 ? uint.MaxValue : 0,
                Request = (flags & 2) != 0 ? 93u : 0, AfterRequest = (flags & 4) != 0 ? 92u : 0,
                Buildings = (flags & 8) != 0 ? 18736 : 0, Islands = (flags & 8) != 0 ? 420 : 0,
                Currency = (flags & 8) != 0 ? long.MaxValue : 0,
                ReuseBody = (flags & 16) != 0, Body = new byte[] { 4, 9, 0, 99 }
            };
            var bytes = PacketExtensions.Encode(edit)!;
            var copy = (PlayerActionPacket)PacketExtensions.Decode(bytes);
            Check(copy.Kind == kind && copy.Origin == edit.Origin && copy.Request == edit.Request &&
                copy.AfterRequest == edit.AfterRequest && copy.Buildings == edit.Buildings && copy.Islands == edit.Islands &&
                copy.Currency == edit.Currency && copy.ReuseBody == edit.ReuseBody && copy.Body.SequenceEqual(edit.Body),
                "compact edit fields");
            if (flags == 18) Check(bytes.Length == 7 + edit.Body.Length, "request header size");
        }
        foreach (byte flags in new byte[] { 7, 16, 32, 64, 128 })
        {
            try { PacketExtensions.Decode(new byte[] { 0, (byte)Packet.PlayerAction, flags }); throw new Exception("invalid edit accepted"); }
            catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException) { }
        }
        Console.WriteLine("PASS 128 compact edit combinations, 7 B request prefix and malformed flags");
    }

    static void MixedFrames()
    {
        var wire = new Queue<byte[]>();
        var rx = new PeerLink((bytes, _) => { wire.Enqueue(bytes); return true; });
        var tx = new PeerLink((bytes, _) => { wire.Enqueue(bytes); return true; });
        void Invalid(byte[] frame)
        {
            try { rx.Receive(frame, out _); throw new Exception("malformed frame accepted"); }
            catch (InvalidDataException) { }
        }
        rx.Pump(0);
        var hello = wire.Dequeue();
        Check(hello.Length == 9, "hello length");
        tx.Receive(hello, out _);
        tx.Pump(0);
        var old = new byte[25];
        hello.CopyTo(old, 0);
        old[3] = 4;
        Invalid(old);
        rx.Receive(wire.Dequeue(), out _);
        Invalid(hello);
        Invalid(hello[..8]);
        var malformed = (byte[])hello.Clone();
        foreach (byte k in new byte[] { 1, 2, 4, 5, 7, 8, 9, 255 })
        {
            malformed[4] = k;
            Invalid(k == 2 || k == 5 ? malformed.Append((byte)1).ToArray() : malformed);
        }
        foreach ((long ticks, long checkpoint, int n) in new (long,long,int)[] {
            (1, -1, 6), (uint.MaxValue, -1, 6), (uint.MaxValue + 1L, -1, 10),
            (Ticks.TicksPerSecond, -1, 10), (99, 12345678901234L, 18) })
        {
            var bytes = PacketExtensions.Encode(new SimulationStepPacket { TicksElapsed = ticks, Checkpoint = checkpoint })!;
            var copy = (SimulationStepPacket)PacketExtensions.Decode(bytes);
            Check(bytes.Length == n && copy.TicksElapsed == ticks && copy.Checkpoint == checkpoint, "step length or time");
            Check(tx.EnqueuePacket(bytes, Packet.SimulationStep), "step not queued");
            tx.Pump(1);
            var f = wire.Dequeue();
            Check(f.Length == n + 13, "step header");
            Invalid(f[..13]);
            Invalid(f.Concat(new byte[1101]).ToArray());
            Check(rx.Receive(f, out _)!.SequenceEqual(bytes), "step bytes");
            Invalid(f);
            rx.Pump(2);
            var ack = wire.Dequeue();
            Check(ack.Length == 9, "ack length");
            tx.Receive(ack, out _);
        }
        foreach (int len in new[] { 0, 3, 5, 9, 15, 17 })
        {
            var bad = new byte[len + 2];
            bad[1] = (byte)Packet.SimulationStep;
            if (len > 0) bad[2] = 1;
            try { PacketExtensions.Decode(bad); throw new Exception("bad step accepted"); }
            catch (InvalidDataException) { }
        }
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[1], new byte[]{1,2,3}, new byte[]{2,1} })
        {
            try { PacketExtensions.PacketFromData(bytes); throw new Exception("bad prefix accepted"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS protocol 5, 19 B step, 9 B receipt, full-width times, malformed frames, protocol 4 rejection");
    }

    static void ProbeModes()
    {
        var wire = new Queue<byte[]>();
        var rx = new PeerLink((bytes, _) => { wire.Enqueue(bytes); return true; }, true, true);
        int ping = 10;
        var tx = new PeerLink((bytes, _) => { wire.Enqueue(bytes); return true; }, true, true, () => ping);
        rx.Pump(0);
        tx.Receive(wire.Dequeue(), out _);
        tx.Pump(0);
        rx.Receive(wire.Dequeue(), out _);
        var first = wire.Dequeue();
        Check(first.Length == 22, "probe layout");
        var bad = (byte[])first.Clone();
        bad[^1] = 3;
        try { rx.Receive(bad, out _); throw new Exception("unknown mode accepted"); }
        catch (InvalidDataException) { }
        rx.Receive(first, out _);
        for (int i = 1; i <= 30; i++) tx.Metrics.Observe((uint)i, (uint)i*100, i*100, i);
        var step = PacketExtensions.Encode(new SimulationStepPacket { TicksElapsed = 1 })!;
        long now = 3100;
        void Step(bool copies, bool stable)
        {
            tx.EnqueuePacket(step, Packet.SimulationStep);
            tx.Pump(now);
            var probe = wire.Dequeue();
            rx.Receive(probe, out _);
            Check(rx.Metrics.RemoteStable == stable, "mode not advertised");
            rx.Receive(first, out _);
            Check(rx.Metrics.RemoteStable == stable, "reordered probe changed mode");
            var reliable = wire.Dequeue();
            tx.Pump(now+16);
            Check(wire.Count == (copies ? 1 : 0), "unnecessary or missing redundant step");
            if (copies)
            {
                var repeat = wire.Dequeue();
                Check(repeat.Length == 15 && rx.Receive(repeat, out _)!.SequenceEqual(step), "early copy");
            }
            Check((rx.Receive(reliable, out _) == null) == copies, "step delivered twice");
            now += 100;
        }
        Step(false, false);
        NetworkPreference.PreferStable = true;
        Step(true, true);
        NetworkPreference.PreferStable = false;
        ping = 100;
        Step(true, false);
        ping = 15;
        tx.Metrics.Observe(37, 3700, 3700, 0);
        now = 3800;
        Step(true, false);
        Console.WriteLine("PASS fresh probes, reordered preference, selective repetition for stable, high ping and missing probes");
    }

    static void InFlightSwitch()
    {
        var wire = new List<byte[]>();
        var rx = new PeerLink((bytes, _) => { wire.Add(bytes); return true; });
        var tx = new PeerLink((bytes, _) => { wire.Add(bytes); return true; });
        rx.Pump(0);
        tx.Receive(wire.Single(), out _);
        wire.Clear();
        tx.Pump(0);
        rx.Receive(wire.Single(), out _);
        wire.Clear();
        var bulk = new byte[512 * 1024];
        new Random(900).NextBytes(bulk);
        tx.EnqueuePacket(bulk, Packet.PlayerAction);
        tx.Pump(1);
        Check(wire.Count == 8 && wire.All(PeerLink.IsBulk), "smooth transfer budget");
        var edit = new byte[]{ 0, (byte)Packet.PlayerAction, 1 };
        tx.EnqueuePacket(edit, Packet.PlayerAction);
        var received = new List<byte[]>();
        for (int i = 1; i < 80; i++)
        {
            foreach (var frame in wire.OrderBy(PeerLink.IsBulk))
            {
                var data = rx.Receive(frame, out _);
                if (data != null) received.Add(data);
                while (rx.TryTakeNext(out var next)) received.Add(next);
            }
            wire.Clear();
            rx.Pump(16*i);
            foreach (var ack in wire) tx.Receive(ack, out _);
            wire.Clear();
            if (tx.Idle && rx.Idle) break;
            NetworkPreference.PreferStable = i%2 == 1;
            tx.Pump(16*i);
            Check(wire.Count(PeerLink.IsBulk) <= (i%2 == 1 ? 4 : 8), "changed transfer budget");
            if (i == 1) Check(wire.Count == 5 && !PeerLink.IsBulk(wire[0]), "command lost priority");
        }
        Check(tx.Idle && rx.Idle && received.Count == 2 && received[0].SequenceEqual(bulk) &&
            received[1].SequenceEqual(edit), "switch lost or reordered data");
        Console.WriteLine("PASS 512 KiB transfer with repeated live mode changes, interleaved command and per-lane budgets");
    }

    static void EditBacklog()
    {
        // A 200 ms stall releases four groups of three frames. More edits
        // continue at 20 Hz. Catch up without running through any edit.
        long frame = Ticks.TicksPerSecond / 60;
        foreach (bool stable in new[] { false, true })
        {
            var clock = new SimulationClock();
            long issued = 12 * frame, consumed = 0;
            clock.Finished(0);
            int edits = 0;
            for (int i = 0; i < 160; i++)
            {
                if (i < 120 && i % 3 == 0) issued += 3 * frame;
                if (clock.Pending == 0 && consumed < issued) clock.Advance(3 * frame, -1);
                long queued = issued - consumed - clock.Pending;
                if (i == 90) Check(issued - consumed <= 6 * frame, "permanent backlog behind edits");
                long step = clock.TakeForFrame(frame, 2 * frame, stable, true, queued);
                Check(step <= frame * 2 && consumed + step <= (edits + 1) * 3 * frame, "processed through a commit");
                consumed += step;
                clock.Finished(consumed);
                if (clock.Pending == 0 && step > 0) edits++;
            }
            Check(edits == 44 && consumed == issued && clock.Pending == 0, "edit stream not fully drained");
        }
        Console.WriteLine("PASS 200 ms stall and continuous 20 Hz edits, bounded delay and no crossed commits");
    }

    static void FramePacing(int hz, bool stable)
    {
        const long second = Ticks.TicksPerSecond;
        long dt = second / hz, batch = second / 30;
        var clock = new SimulationClock();
        int idle = 0, legacyIdle = 0;
        long issued = 0, applied = 0, legacy = 0;
        clock.Finished(0);
        for (int i = 0; i < hz * 15; i++)
        {
            if (i*dt >= issued)
            {
                issued += batch;
                legacy += batch;
                clock.Advance(batch, -1);
            }
            if (legacy == 0) legacyIdle++;
            legacy -= Math.Min(legacy, batch);
            long advance = clock.TakeForFrame(dt, batch, stable, false);
            Check(advance >= 0 && advance <= batch && applied+advance <= issued, "predicted unissued ticks");
            if (advance < dt/4) idle++;
            applied += advance;
            clock.Finished(applied);
            Check(issued - applied == clock.Pending && clock.Pending <= second/6, "unbounded drift");
        }
        Check(idle <= 1 && (hz == 30 || legacyIdle > 0), "uneven playout");
        issued += batch;
        clock.Advance(batch, issued);
        Check(clock.BoundaryPending, "missing barrier");
        while (clock.Pending > 0)
        {
            long step = clock.TakeForFrame(dt, batch, stable, true);
            Check(step > 0 && step <= batch, "checkpoint stalled");
            applied += step;
            clock.Finished(applied);
        }
        Check(!clock.BoundaryPending && applied == issued && clock.TakeForFrame(dt, batch, stable, false) == 0, "crossed barrier");
        Console.WriteLine($"PASS {hz} Hz stable={stable} near-idle frames {legacyIdle}->{idle}, exact checkpoint and stop");
    }
}
