using UnityEngine;

namespace Shapez2Multiplayer
{
    // Receive before scheduled actions. Send after this frame's edits, once
    // per frame so a redundant copy still goes into a separate datagram.
    [DefaultExecutionOrder(-500)]
    public class MultiplayerDontDestroyObject : MonoBehaviour
    {
        public void Update()
        {
            MultiplayerCore.Update();
        }

        public void LateUpdate()
        {
            MultiplayerCore.socketManager?.PumpLinks();
            MultiplayerCore.connectionManager?.PumpLink();
        }
    }
}
