using Game.HUD.QuestArea.PinnedShapes;
using System.IO;

namespace Shapez2Multiplayer.Packets
{
    public class PinChangePacket : IPacket
    {
        public IPin Pin;
        public bool Remove;
        public PinChangePacket() { }
        public PinChangePacket(IPin pin, bool remove)
        {
            Pin = pin;
            Remove = remove;
        }

        public void Decode(Stream stream)
        {
            using BinaryReader reader = new BinaryReader(stream);
            Remove = reader.ReadBoolean();
            Pin = PinFactory.Deserialize(reader.ReadString());
        }

        public bool Encode(Stream stream)
        {
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(Remove);
            writer.Write(Pin.Serialize());
            return true;
        }

        public void Handle(IConnection? connection, InfoConnection? routedFrom = null)
        {
            Shapez2Multiplayer.IgnorePinEvents = true;
            try
            {
                var pins = Shapez2Multiplayer.GameSessionOrchestrator!.LocalPlayer.HUDData.Pins;
                if (Remove) pins.TryUnpin(Pin);
                else pins.TryPin(Pin);
            }
            finally { Shapez2Multiplayer.IgnorePinEvents = false; }
        }
    }
}
