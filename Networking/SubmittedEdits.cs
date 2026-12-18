using Shapez2Multiplayer.Packets;
using System.Collections.Generic;
using System.IO;

namespace Shapez2Multiplayer.Networking
{
    // Keep an immutable copy of the submitted bytes until the corresponding
    // decision. The host can acknowledge an unchanged blueprint in a few bytes.
    internal sealed class SubmittedEdits
    {
        private const int Capacity = 16 * 1024 * 1024;
        private readonly Dictionary<uint, byte[]> copies = new Dictionary<uint, byte[]>();
        private int size;

        public void Retain(PlayerActionPacket packet)
        {
            if (packet.Kind != EditKind.Edit || packet.Body.Length == 0 || copies.Count >= 512 ||
                packet.Body.Length > Capacity - size) return;
            copies.Add(packet.Request, packet.Body);
            size += packet.Body.Length;
            packet.ReuseBody = true;
        }

        public void Complete(PlayerActionPacket reply)
        {
            if (copies.Remove(reply.Request, out var saved)) size -= saved.Length;
            if (!reply.ReuseBody) return;
            if (reply.Kind != EditKind.Edit || reply.Body.Length != 0 || saved == null)
                throw new InvalidDataException("Missing or invalid local copy of acknowledged edit");
            reply.Body = saved;
            reply.ReuseBody = false;
        }

        public void Clear()
        {
            copies.Clear();
            size = 0;
        }
    }
}
