// Firefly's attack / stun camera for every player. Story-specific (the Firefly fight), so it is kept apart from the
// general camera script it came from (Origins/Core/SplitScreenCameraMirror.cs), whose log, options and player lookup it
// uses. Option camera_firefly_attack_for_all (default true).
using BmSDK;
using BmSDK.BmGame;
using BmSDK.BmScript;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class SplitScreenFireflyStunCam : Script
{
    private static void Log(string s) => SplitScreenCameraMirror.Log(s);
    private static bool On => SplitScreenCameraMirror.On;
    private static bool Opt(string name) => SplitScreenCameraMirror.Opt(name);
    private static RPlayerController? Pc(int i) => SplitScreenCameraMirror.Pc(i);

    // ---- Firefly's attack/stun camera (MFireFlyStunCam): a camera actor the game puts on P1's view for about 2.5 s when
    // Firefly attacks or is stunned. While it runs, every other player's camera is put on the same camera actor too, and
    // back on their own character when it ends.
    private static readonly bool[] s_onStunCam = new bool[4];

    [Redirect(typeof(MFireFlyStunCam), nameof(MFireFlyStunCam.StartCam))]
    private static void StunCamStart(MFireFlyStunCam self, Actor target, MFireFlyStunCam.FSpecialCamConfig cfg)
    {
        self.StartCam(target, cfg);
        Log($"Firefly's attack camera {self.Name} starts on {(self.RPC as GameObject)?.Name.ToString() ?? "none"}'s view");
        if (!On || !Opt("camera_firefly_attack_for_all"))
        {
            return;
        }
        for (var i = 1; i < 4; i++)
        {
            if (Pc(i) is not { } pc || ReferenceEquals(pc, self.RPC) || pc.bCinematicMode || pc.PlayerCamera is not R3rdPersonCamera cam)
            {
                continue;
            }
            try
            {
                cam.SetCameraTarget(self);
                s_onStunCam[i] = true;
                Log($"P{i + 1}'s camera put on Firefly's attack camera too");
            }
            catch (Exception e)
            {
                Log($"P{i + 1}: attack camera failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    [Redirect(typeof(MFireFlyStunCam), nameof(MFireFlyStunCam.EndCam))]
    private static void StunCamEnd(MFireFlyStunCam self)
    {
        self.EndCam();
        for (var i = 1; i < 4; i++)
        {
            if (!s_onStunCam[i])
            {
                continue;
            }
            s_onStunCam[i] = false;
            try
            {
                if (Pc(i)?.PlayerCamera is R3rdPersonCamera cam)
                {
                    cam.RevertCameraTarget(0.3f, false, false);
                    Log($"P{i + 1}'s camera back on its character after Firefly's attack camera");
                }
            }
            catch (Exception e)
            {
                Log($"P{i + 1}: leaving the attack camera failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
