using Shapez2Multiplayer.Packets;
using Game.Core.Coordinates;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("NetworkTests")]

namespace Shapez2Multiplayer.Networking
{
    // One session's reversible edits, in request order. The game's undo stacks
    // always represent confirmed history, even while the map shows local edits.
    internal sealed class PredictionWindow
    {
        internal const int MaxRequests = 128;
        internal const int MaxChanges = 256;
        internal const int MaxBody = 16 * 1024;

        internal sealed class Applied
        {
            public readonly IPlayerAction Action, Inverse;
            public readonly int Changes, Delta;
            public readonly HashSet<GlobalTileCoordinate> Tiles;
            public Applied(IPlayerAction action, IPlayerAction inverse, int changes, int delta, HashSet<GlobalTileCoordinate> tiles)
            {
                Action = action;
                Inverse = inverse;
                Tiles = tiles;
                Changes = changes;
                Delta = delta;
            }
        }

        private readonly List<(PlayerActionPacket request, Applied edit)> pending = new List<(PlayerActionPacket, Applied)>();
        private readonly Func<PlayerActionPacket, IPlayerAction?, int, Applied?> apply;
        private readonly Action<Applied> revert;
        private int changes;
        public int Delta { get; private set; }
        public bool Active => pending.Count != 0;
        public bool IsFirst(uint request) => Active && pending[0].request.Request == request;
        public bool IsLatest(uint request) => Active && pending[^1].request.Request == request;

        public PredictionWindow(Func<PlayerActionPacket, IPlayerAction?, int, Applied?> apply, Action<Applied> revert)
        {
            this.apply = apply;
            this.revert = revert;
        }

        public bool Overlaps(IEnumerable<GlobalTileCoordinate> tiles)
        {
            // Bound temporary storage by the prediction window even when the
            // incoming blueprint spans thousands of tiles.
            return Occupied().Overlaps(tiles);
        }

        public HashSet<GlobalTileCoordinate> Occupied()
        {
            var occupied = new HashSet<GlobalTileCoordinate>();
            foreach (var item in pending) occupied.UnionWith(item.edit.Tiles);
            return occupied;
        }

        public void Clear()
        {
            pending.Clear();
            Delta = changes = 0;
        }

        public bool Predict(PlayerActionPacket request, IPlayerAction? action)
        {
            if (request.Kind != EditKind.Edit || request.Body.Length > MaxBody ||
                pending.Count >= MaxRequests || changes >= MaxChanges) return false;
            var edit = apply(request, action, MaxChanges - changes);
            if (edit == null) return false;
            pending.Add((request, edit));
            changes += edit.Changes;
            Delta += edit.Delta;
            return true;
        }

        // A byte-identical host echo confirms an existing edit, including when a
        // later prediction has already replaced or removed that very building.
        public Applied? Confirm(PlayerActionPacket commit)
        {
            if (!Active || commit.Kind != EditKind.Edit) return null;
            var (request, edit) = pending[0];
            if (request.Request != commit.Request || !request.Body.AsSpan().SequenceEqual(commit.Body)) return null;
            pending.RemoveAt(0);
            changes -= edit.Changes;
            Delta -= edit.Delta;
            return edit;
        }

        public void Reconcile(uint? resolvedRequest, Action applyAuthority)
        {
            if (!Active) { applyAuthority(); return; }
            var replay = pending.ToArray();
            for (int i = replay.Length - 1; i >= 0; --i) revert(replay[i].edit);
            Clear();
            applyAuthority();
            foreach (var item in replay)
            {
                if (item.request.Request == resolvedRequest) continue;
                // Re-resolve coordinates after rollback. Never reuse IDs of a
                // speculative building or transmit a command a second time.
                try { Predict(item.request, null); }
                catch (StaleEditException) { /* Await the host decision for this request. */ }
            }
        }
    }
}
