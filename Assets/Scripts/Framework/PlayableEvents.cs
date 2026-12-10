public static class PlayableEvents
{
    public static void Started() => Emit("CHALLENGE_STARTED");
    public static void Progress25() => Emit("CHALLENGE_PASS_25");
    public static void Progress50() => Emit("CHALLENGE_PASS_50");
    public static void Progress75() => Emit("CHALLENGE_PASS_75");
    public static void Solved() => Emit("CHALLENGE_SOLVED");
    public static void CtaClicked() => Emit("CTA_CLICKED");

    private static void Emit(string eventName)
    {
#if UNITY_LUNA
        TrackAppLovinEvent(eventName);
#elif UNITY_EDITOR
        UnityEngine.Debug.Log("[PlayableEvents] " + eventName);
#endif
    }

#if UNITY_LUNA
    [Bridge.Template(
        "(function (name) { try { " +
        "var sdk = typeof window !== 'undefined' && window.ALPlayableAnalytics; " +
        "if (sdk && typeof sdk.trackEvent === 'function') sdk.trackEvent(name); " +
        "} catch (error) {} })({eventName})")]
    private static extern void TrackAppLovinEvent(string eventName);
#endif
}
