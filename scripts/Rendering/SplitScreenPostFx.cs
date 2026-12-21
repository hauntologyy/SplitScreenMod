using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port: bloom / depth-of-field are computed with player 1's view, so P2's pane shows ghosted copies of
// bright things (e.g. the AMERTEK sign blurred into the sky). Ported from the City mod's script-level workaround
// (the native blur detours are address-specific and are not ported): while 2+ players are in the game, switch bloom,
// DOF and the camera-driven DOF paths off for everyone, so both players get the same (un-ghosted) image.
// Turn it off with disable_post_fx = false in mod.toml.
[Script]
public sealed class SplitScreenPostFx : Script
{
    private static bool Enabled()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("disable_post_fx", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default below
        }
        return true;
    }

    private static int s_logs;
    private static long s_nextVolumes;

    public override void OnTick()
    {
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count >= 2 && Enabled())
            {
                Apply();
            }
        }
        catch (Exception e)
        {
            if (s_logs++ < ModLog.Cap(5))
            {
                ModLog.Write($"PostFx: failed: {e.GetType().Name}: {e.Message}");
            }
        }

        base.OnTick();
    }

    private static void Apply()
    {
        if (!Etkramer.SplitScreen.World.SplitScreenWorldGate.Settled)
        {
            s_nextVolumes = 0;
            return;
        }

        var engine = Game.GetEngine();
        var worldInfo = Game.GetWorldInfo();

        // Volume settings are static level data, so rewriting them every frame is wasted work: once a second is plenty.
        var now = Environment.TickCount64;
        var doVolumes = now >= s_nextVolumes;
        if (doVolumes)
        {
            s_nextVolumes = now + 1000;
        }

        for (var v = doVolumes ? worldInfo.HighestPriorityPostProcessVolume : null; v != null; v = v.NextLowerPriorityVolume)
        {
            var s = v.Settings;

            s.bOverride_EnableBloom = true;
            s.bEnableBloom = false;
            s.bOverride_Bloom_Scale = true;
            s.Bloom_Scale = 0f;

            s.bOverride_EnableDOF = true;
            s.bEnableDOF = false;
            s.bOverride_bEnableHighQualityDOF = true;
            s.bEnableHighQualityDOF = false;
            s.bOverride_DOF_MaxNearBlurAmount = true;
            s.DOF_MaxNearBlurAmount = 0f;
            s.bOverride_DOF_MaxFarBlurAmount = true;
            s.DOF_MaxFarBlurAmount = 0f;
            s.bOverride_DOF_MinBlurAmount = true;
            s.DOF_MinBlurAmount = 0f;
            s.bOverride_DOF_BlurKernelSize = true;
            s.DOF_BlurKernelSize = 0f;

            s.bOverride_EnableMotionBlur = true;
            s.bEnableMotionBlur = false;
            s.bOverride_MotionBlur_Amount = true;
            s.MotionBlur_Amount = 0f;
            s.bOverride_MotionBlur_FullMotionBlur = true;
            s.MotionBlur_FullMotionBlur = false;

            v.Settings = s;
        }

        foreach (var player in engine.GamePlayers)
        {
            var camera = (player.Actor as RPlayerController)?.PlayerCamera as R3rdPersonCamera;
            var dofManager = camera?.DOFManager;
            if (dofManager == null)
            {
                continue;
            }

            // Zoom / gadget DOF bypasses the volume settings, so clear the per-camera DOF manager too.
            dofManager.ResetBlurs();
            dofManager.Dof = DisableDof(dofManager.Dof);
            dofManager.OldDof = DisableDof(dofManager.OldDof);
            dofManager.ChangedDof = false;

            // The resonator patches post-process directly.
            camera!.ResonatorScreenScene_DOFNear = 0f;
            camera.ResonatorScreenScene_DOFFar = 0f;
            camera.ResonatorScreenScene_DOFFalloff = 0f;
            camera.ResonatorScreenScene_DOFRadius = 0f;
            camera.ResonatorScreenScene_DOFDistance = 0f;
        }
    }

    private static RDOFManager.FDofStruct DisableDof(RDOFManager.FDofStruct dof)
    {
        dof.bEnableDOF = false;
        dof.MaxNearBlurAmount = 0f;
        dof.MaxFarBlurAmount = 0f;
        dof.BlurKernelSize = 0f;
        return dof;
    }
}
