namespace Shapez2Multiplayer.Networking
{
    // One choice per game process. Probes carry the preference independently
    // for every connection, so changing it never resets an in-flight transfer.
    internal static class NetworkPreference
    {
        internal static volatile bool PreferStable;

        internal static string Name(bool stable, bool chinese) => chinese
            ? (stable ? "稳定优先" : "流畅优先")
            : (stable ? "Stability" : "Smooth");
    }
}
