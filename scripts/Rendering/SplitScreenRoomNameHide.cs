using BmSDK;
using BmSDK.BmGame;

namespace Etkramer.SplitScreen.Rendering;

// 2026-12-12 (user: hide the location banners in split screen, remove P2's banner). The location name banner shown on
// entering a district (RHudExtensionRoomName) is only P1's; a copy for P2 crashed the game when its Flash clip had
// unloaded, so instead no banner is shown while two players are in. The game shows it with ShowRoomName, then
// TriggerRoomName from the banner's LoadComplete; both are skipped. Option hide_room_name (default true).
// The test option room_name_always_shown (SplitScreenHudLayout) still shows it.
[Script]
public sealed class SplitScreenRoomNameHide : Script
{
    private static int s_logs;

    private static bool Option(string key, bool def)
    {
        try
        {
            return SplitScreen.Instance.Options.TryGetValue(key, out var v) ? Convert.ToBoolean(v) : def;
        }
        catch
        {
            return def;
        }
    }

    private static bool Hide(string what)
    {
        try
        {
            /* 2026-12-12: hidden in multiplayer too (user) */ if ((!SplitScreenHudMode.CoOp && !SplitScreenHudMode.Multiplayer) || !Option("hide_room_name", true) || Option("room_name_always_shown", false))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
        if (s_logs++ < 20)
        {
            ModLog.Write($"RoomName: {what} skipped (hide_room_name, two players)");
        }
        return true;
    }

    [Redirect(typeof(RHudExtensionRoomName), nameof(RHudExtensionRoomName.ShowRoomName))]
    private static void ShowRoomNameRedirect(RHudExtensionRoomName self, FString name)
    {
        if (!Hide($"ShowRoomName(\"{name}\")"))
        {
            self.ShowRoomName(name);
        }
    }

    [Redirect(typeof(RHudExtensionRoomName), nameof(RHudExtensionRoomName.TriggerRoomName))]
    private static void TriggerRoomNameRedirect(RHudExtensionRoomName self, FString name)
    {
        if (!Hide($"TriggerRoomName(\"{name}\")"))
        {
            self.TriggerRoomName(name);
        }
    }
}
