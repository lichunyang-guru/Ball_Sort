using UnityEngine;

public static class Utils
{
    private const string IosStoreUrl = "https://apps.apple.com/us/app/ball-sort-puzzle-color-game/id1625097467";
    private const string AndroidStoreUrl = "https://play.google.com/store/apps/details?id=ball.sort.puzzle.color.sorting.bubble.games";
    private static bool storeJumped;
    public static bool HasStoreJumped => storeJumped;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetSession()
    {
        storeJumped = false;
    }

    public static void OpenStore()
    {
        storeJumped = true;
        Luna.Unity.LifeCycle.GameEnded();
        Luna.Unity.Playable.InstallFullGame(IosStoreUrl, AndroidStoreUrl);
    }
}
