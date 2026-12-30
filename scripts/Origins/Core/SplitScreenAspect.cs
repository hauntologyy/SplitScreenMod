using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// Fixes the "squashed" image in full-screen 2-player layouts.
//
// The game's camera carries its own aspect-ratio values (Camera.DefaultAspectRatio,
// Camera.ConstrainedAspectRatio, Camera.ViewTarget.AspectRatio and R3rdPersonCamera.LoadedAspectRatio),
// normally 16:9. When a pane is no longer 16:9 (e.g. 8:9 for side-by-side) the 3D view is still built
// for 16:9 and then squeezed into the pane. Here we keep those values equal to each pane's real
// aspect ratio - both once per tick and immediately after the game's own per-frame camera update,
// because the game resets some of them every frame.
//
// Active for 2 players (co-op) and, since 2026-12-12, 3-4 players (multiplayer), with letterboxing = false. Values that
// look like a deliberate override (e.g. a cinematic's own aspect ratio) are left alone, and P1's original values are
// restored when the extra players leave.
//
// Multiplayer (user 2026-12-12: "p1 top center, work out the aspect ratio to unstretch it and keep the wide view"): with
// three players the game gives P1 the whole top half (32:9 on a 16:9 screen) and P2 / P3 a 16:9 pane each below. Every
// pane gets its real aspect, and a pane wider than the screen gets a wider field of view in proportion
// (tan(fov/2) * paneAspect / screenAspect), so it shows a normal view's height and more to the sides instead of a zoomed
// strip. 16:9 panes are unchanged. The co-op camera changes (FOV scale keys, centred combat framing) stay co-op only.
// [options] multiplayer_aspect_fix = true, multiplayer_wide_fov = true (false = correct shape, game's own FOV).
[Script]
public sealed class SplitScreenAspect : Script
{
    private const float Tolerance = 0.02f;
    private const int MaxChangeLogs = 40;

    private static bool s_saved;
    private static float s_origDefault;
    private static float s_origConstrained;
    private static float s_origViewTarget;
    private static float s_origLoaded;
    private static bool s_origConstrainFlag; // 2026-12-24: P1's bConstrainAspectRatio before the camera method

    // Per player (index * 4 + slot): the value we last wrote. Slots: 0 Default, 1 Constrained, 2 ViewTarget, 3 Loaded.
    private static readonly float[] s_lastWritten = new float[16];
    private static readonly string?[] s_lastLog = new string?[4];
    private static int s_changeLogs;
    private static bool s_failed;
    private static float s_fullAspect;

    // ---- FOV scale (fullscreen 2P panes) ----------------------------------------------------
    // The game builds POV.FOV from its own FOV angle (70 -> 86.067, i.e. a 4:3 horizontal FOV) and
    // the engine turns that into the pane's projection. Changing LocalPlayer.AspectRatioAxisConstraint
    // made no visible difference, so we scale the FOV ourselves: tan(halfFov') = tan(halfFov) * scale.
    // scale 1 = untouched, ~1.5-2 = wider view (LEGO-style). Tunable live: PageUp / PageDown change it
    // by 0.1, Home resets it to the [options] fov_scale value of mod.toml.
    private const float FovScaleStep = 0.1f;
    private static float s_fovScale = -1f;
    private static readonly float[] s_fovBase = new float[4];
    private static readonly float[] s_fovWritten = new float[4];
    private static int s_fovLogs;

    private static float ConfigFovScale()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("fov_scale", out var v))
            {
                return Math.Clamp(Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture), 0.25f, 4f);
            }
        }
        catch
        {
            // fall through to default
        }
        return 1.5f;
    }

    private static float FovScale => s_fovScale > 0f ? s_fovScale : (s_fovScale = ConfigFovScale());

    public override void OnKeyDown(Keys key)
    {
        if (key == Keys.Insert)
        {
            ReadCenterOptions();
            s_centerCamera = !s_centerCamera;
            ModLog.Write($"CenterCamera: {(s_centerCamera ? "on" : "off")}");
        }

        if (Game.GetEngine().GamePlayers.Count >= 3)
        {
            // multiplayer: the keys change the wide pane's extra zoom-out (user 2026-12-12: P1 a little zoomed out)
            float? wide = key switch
            {
                Keys.PageUp => WideExtra + 0.05f,
                Keys.PageDown => WideExtra - 0.05f,
                Keys.Home => ConfigWideExtra(),
                _ => null,
            };
            if (wide.HasValue)
            {
                s_wideExtra = Math.Clamp(wide.Value, 0.5f, 2f);
                ModLog.Write($"FovScale: wide pane (P1) extra zoom-out now {s_wideExtra:0.00} (set multiplayer_wide_fov_extra = {s_wideExtra:0.00} in mod.toml to keep it)");
            }
            base.OnKeyDown(key);
            return;
        }

        float? next = key switch
        {
            Keys.PageUp => FovScale + FovScaleStep,
            Keys.PageDown => FovScale - FovScaleStep,
            Keys.Home => ConfigFovScale(),
            _ => null,
        };

        if (next.HasValue)
        {
            s_fovScale = Math.Clamp(next.Value, 0.25f, 4f);
            ModLog.Write($"FovScale: now {s_fovScale:0.00}");
        }

        base.OnKeyDown(key);
    }

    private static float ScaleFov(float fov, float scale)
    {
        var half = Math.Clamp(fov, 1f, 170f) * MathF.PI / 360f;
        var scaled = 2f * MathF.Atan(MathF.Tan(half) * scale) * 180f / MathF.PI;
        return Math.Clamp(scaled, 1f, 170f);
    }

    // Applied right after the game's own camera update. If the game recomputed POV.FOV this frame we
    // scale the fresh value; if it left our previous write in place we reuse the stored base, so the
    // scale never compounds.
    // 2026-12-24 (camera method, ported from City): paneFactor = NarrowFactor(pane), the correction that keeps a narrow
    // pane's view the same as under the old matrix fix (see ApplyTo). Any camera, not only the third-person one.
    private static void ApplyFov(Camera cam, int i, float? scaleOverride = null, float paneFactor = 1f)
    {
        // one full-screen view on the frontend: keep the game's own FOV
        var scale = (Etkramer.SplitScreen.SplitScreen.SingleView ? 1f : scaleOverride ?? FovScale) * paneFactor;

        try
        {
            var cur = cam.CameraCache.POV.FOV;
            var bas = Math.Abs(cur - s_fovWritten[i]) < 0.001f && s_fovBase[i] > 0f ? s_fovBase[i] : cur;
            var target = Math.Abs(scale - 1f) < 0.001f ? bas : ScaleFov(bas, scale);

            // POV is a struct property, so copy it, change FOV and assign the copy back.
            var cachePov = cam.CameraCache.POV;
            cachePov.FOV = target;
            cam.CameraCache.POV = cachePov;
            try
            {
                var viewPov = cam.ViewTarget.POV;
                viewPov.FOV = target;
                cam.ViewTarget.POV = viewPov;
            }
            catch
            {
                // ViewTarget.POV is optional; CameraCache is what the view uses.
            }

            s_fovBase[i] = bas;
            s_fovWritten[i] = target;

            if (s_fovLogs < 12 && Math.Abs(cur - target) > 0.001f)
            {
                s_fovLogs++;
                ModLog.Write($"FovScale P{i + 1}: POV.FOV {cur:0.##} -> {target:0.##} (scale {scale:0.00}, readback {cam.CameraCache.POV.FOV:0.##})");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"FovScale disabled after error: {e.GetType().Name}: {e.Message}");
            s_fovScale = 1f;
        }
    }

    public override void OnTick()
    {
        try
        {
            TickApply();
        }
        catch (Exception e)
        {
            Fail("tick", e);
        }

        base.OnTick();
    }

    // Runs right after the game's own per-frame camera update, which is where the game resets
    // some of the aspect values. Re-applying here makes ours the last write before rendering.
    [Redirect(typeof(R3rdPersonCamera), nameof(R3rdPersonCamera.UpdateCamera))]
    private static void UpdateCameraRedirect(R3rdPersonCamera self, float deltaTime)
    {
        var owner = -1;
        try
        {
            if (!s_failed && s_saved && IsActive())
            {
                owner = OwnerIndex(self);
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"OwnerIndex failed: {e.GetType().Name}: {e.Message}");
        }

        self.UpdateCamera(deltaTime);

        try
        {
            if (owner < 0 || s_failed || !s_saved || !IsActive())
            {
                return;
            }

            var player = Game.GetEngine().GamePlayers[owner];
            if (player != null && TryGetPaneAspect(player, out var aspect))
            {
                ApplyTo(self, owner, aspect, "UpdateCamera");
                if (Multiplayer)
                {
                    // multiplayer: shape fixed above; a pane wider than the screen sees wider, nothing else is changed
                    ApplyFov(self, owner, WideFovScale(aspect), NarrowFactor(aspect));
                    return;
                }
                try
                {
                    ApplyCombatFraming(self, owner);
                }
                catch (Exception e)
                {
                    s_centerCamera = false;
                    ModLog.Write($"CombatCam disabled after error: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
                }
                ApplyFov(self, owner, null, NarrowFactor(aspect));
            }
        }
        catch (Exception e)
        {
            Fail("UpdateCamera", e);
        }
    }

    // Which of the two players owns this camera (-1 if neither).
    private static int OwnerIndex(R3rdPersonCamera self)
    {
        var engine = Game.GetEngine();
        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var actor = engine.GamePlayers[i]?.Actor;
            if (actor == null)
            {
                continue;
            }

            if (
                ReferenceEquals(actor.PlayerCamera, self)
                || ReferenceEquals(self.PCOwner, actor)
                || actor.PlayerCamera?.Equals(self) == true
            )
            {
                return i;
            }
        }
        return -1;
    }

    // ---- Forced combat-style camera -------------------------------------------------------------
    // CamProbe (v14/v15 logs) showed two things:
    //  1. The walk/run cameras are off-centre: WalkCamConfig's sit offset is <-76, 86, -16> .. <0, 25, 60>, a
    //     sideways (Y) shoulder offset, so in a narrow 8:9 pane the player is pushed to the pane edge.
    //  2. R3rdPersonCamera's *CamConfig properties are get-only and return COPIES, so editing them (v15)
    //     changes nothing: the probe still read <-76, 86, -16> afterwards.
    // What does stick is CameraCache.POV (the FOV scale already relies on that). So instead of editing configs we
    // post-process the camera the game just placed: slide it sideways until the pawn is on the view's centre line,
    // and pull it back along its own view direction until it is as far from the pawn as the combat camera
    // (CombatWalkCamConfig: 86 boom + 300 sit offset behind, centred). The result is the combat (centred) framing
    // in every non-combat state, for both panes. Insert toggles it; [options] center_camera sets the start state,
    // combat_cam_distance overrides the pull-back distance (units, default: read from CombatWalkCamConfig).
    private static bool s_centerCamera = true;
    private static bool s_centerInit;
    private static readonly float[] s_combatBack = { -1f, -1f, -1f, -1f };
    private static float s_optBack = 200f; // [options] combat_cam_distance: how far behind the player the camera sits when not running
    private static int s_centerLogs;
    private static readonly int[] s_centerFrame = new int[4];

    private static void ReadCenterOptions()
    {
        if (s_centerInit)
        {
            return;
        }

        s_centerInit = true;
        var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
        if (opts == null)
        {
            return;
        }

        if (opts.TryGetValue("center_camera", out var v))
        {
            s_centerCamera = Convert.ToBoolean(v);
        }
        if (opts.TryGetValue("combat_cam_distance", out var d))
        {
            s_optBack = Convert.ToSingle(d, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static bool ReadBool(object obj, string name)
    {
        try
        {
            return obj.GetType().GetProperty(name)?.GetValue(obj) is true;
        }
        catch
        {
            return false;
        }
    }

    // How far behind the pivot the combat camera sits: boom length + the sit offset's forward component.
    private static float CombatBack(R3rdPersonCamera cam, int i)
    {
        if (s_optBack > 0f)
        {
            return s_optBack;
        }
        if (s_combatBack[i] > 0f)
        {
            return s_combatBack[i];
        }

        var back = 386f; // 86 + 300, from the probe
        try
        {
            var cfg = typeof(R3rdPersonCamera).GetProperty("CombatWalkCamConfig")?.GetValue(cam);
            if (cfg != null)
            {
                var t = cfg.GetType();
                var dist = Convert.ToSingle(t.GetProperty("MinFreeCameraDistance")?.GetValue(cfg) ?? 86f);
                var sit = (Vector3)t.GetProperty("StateFreeCameraSitOffsetMin")!.GetValue(cfg)!;
                var b = dist - sit.X;
                if (b > 50f && b < 1500f)
                {
                    back = b;
                }
            }
        }
        catch
        {
            // keep the probe value
        }

        s_combatBack[i] = back;
        ModLog.Write($"CombatCam P{i + 1}: pull-back distance {back:0.#}");
        return back;
    }

    // Called right after the game's UpdateCamera, before the FOV write (which copies the whole POV, so our
    // Location survives).
    private static void ApplyCombatFraming(R3rdPersonCamera cam, int i)
    {
        ReadCenterOptions();
        if (!s_centerCamera)
        {
            return;
        }

        NativeCenter(cam, i);
        if (s_nativeBoomOk)
        {
            return; // the game now places the camera itself, collision included
        }

        // The game's own combat camera, locked cameras and alternative cameras are left alone.
        if (
            ReadBool(cam, "bIsCombatCamera")
            || ReadBool(cam, "LockInPlace")
            || ReadBool(cam, "CameraLocked")
            || ReadBool(cam, "bAlternativeCam")
        )
        {
            return;
        }

        var pawn = Game.GetEngine().GamePlayers[i]?.Actor?.Pawn;
        if (pawn == null)
        {
            return;
        }

        var pov = cam.CameraCache.POV;
        var yaw = Convert.ToSingle(pov.Rotation.Yaw) * MathF.PI / 180f;
        var pitch = Convert.ToSingle(pov.Rotation.Pitch) * MathF.PI / 180f;
        var fwd = new Vector3(MathF.Cos(pitch) * MathF.Cos(yaw), MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch));
        var right = new Vector3(-MathF.Sin(yaw), MathF.Cos(yaw), 0f); // UE is left-handed: yaw 90 faces +Y, right is -X

        var pivot = pawn.Location + new Vector3(0f, 0f, 25f); // CombatWalkCamConfig.CameraPivotOffset
        var d = pivot - pov.Location;
        var boom = Vector3.Dot(d, fwd); // how far in front of the camera the player is
        var lateral = Vector3.Dot(d, right); // how far off the centre line

        // Only touch the normal third-person chase view: player roughly in front, within a sane range.
        if (boom < 40f || boom > 700f || MathF.Abs(lateral) > 400f)
        {
            return;
        }

        var want = CombatBack(cam, i);
        var pull = MathF.Max(0f, want - boom);
        var moved = pov.Location + right * lateral - fwd * pull;

        moved = ClampToWorld(pawn, pivot, moved, i);

        if (s_centerLogs < 16 && (MathF.Abs(lateral) > 1f || pull > 1f) && ++s_centerFrame[i] % 120 == 1)
        {
            s_centerLogs++;
            ModLog.Write(
                $"CombatCam P{i + 1}: boom {boom:0.#} lateral {lateral:0.#} -> shift {lateral:0.#} right, pull {pull:0.#} back (cam {pov.Location} -> {moved})"
            );
        }

        pov.Location = moved;
        cam.CameraCache.POV = pov;
        try
        {
            var viewPov = cam.ViewTarget.POV;
            viewPov.Location = moved;
            cam.ViewTarget.POV = viewPov;
        }
        catch
        {
            // ViewTarget.POV is optional; CameraCache is what the view uses.
        }
    }

    // ---- Native shoulder-offset removal ----------------------------------------------------------
    // CamScan showed R3rdPersonCamera keeps its states in one table: FreeCameraStateConfigs_N starts at camera+0x4fc+0x88*N
    // (StateFreeCameraSitOffsetMin; Max is +0xc, the 4:3 variants +0x6c (Min) / +0x60 (Max)). The SDK getters return copies, so
    // here the Y (sideways shoulder) floats are written in place, once per camera object, after checking the memory holds the
    // very values the SDK reports. The game then centres the player itself and the post-process below has nothing left to fix.
    // [options] camera_native_center = true, camera_native_configs = [0, 1, 2, 26, 35]
    private const int CfgBase = 0x4fc;
    private const int CfgStride = 0x88;
    private static readonly HashSet<IntPtr> s_nativeDone = new();
    private static bool s_nativeFailed;
    private static int s_nativeGen = -1;
    // Set once the camera's own boom carries the combat distance: the game's collision then shortens it at walls, and the
    // post-process pull-back / trace below must not push it back out again.
    private static bool s_nativeBoomOk;
    private static int s_nativeCenterOn = -1;
    private static readonly (string Name, int Off)[] s_sitFields =
    {
        ("StateFreeCameraSitOffsetMin", 0x00),
        ("StateFreeCameraSitOffsetMax", 0x0c),
        ("StateFreeCamera43SitOffsetMax", 0x60),
        ("StateFreeCamera43SitOffsetMin", 0x6c),
    };

    private static int[] NativeConfigs()
    {
        var def = new[] { 0, 1, 2, 26, 35 };
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("camera_native_configs", out var v) && v is Tomlyn.Model.TomlArray arr)
            {
                var list = new List<int>();
                for (var k = 0; k < arr.Count; k++)
                {
                    list.Add(Convert.ToInt32(arr[k], System.Globalization.CultureInfo.InvariantCulture));
                }
                return list.ToArray();
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    private static unsafe void NativeCenter(R3rdPersonCamera cam, int i)
    {
        if (s_nativeCenterOn < 0)
        {
            s_nativeCenterOn = OptF("camera_native_center", 1f) > 0f ? 1 : 0; // read once per mod load: this runs every frame
        }
        if (s_nativeFailed || s_nativeCenterOn == 0)
        {
            return;
        }

        // a new level builds new camera objects (their memory can reuse an old address), so forget the old ones
        if (s_nativeGen != Etkramer.SplitScreen.World.SplitScreenWorldGate.Generation)
        {
            s_nativeGen = Etkramer.SplitScreen.World.SplitScreenWorldGate.Generation;
            s_nativeDone.Clear();
        }

        var basePtr = cam.Ptr;
        if (basePtr == IntPtr.Zero || !s_nativeDone.Add(basePtr))
        {
            return;
        }

        try
        {
            var written = 0;
            var skipped = 0;
            var boomed = 0;

            // Combat-style distance, done by the game: every listed state moves back by the same amount, so the walk camera ends up
            // at the combat distance and states that sit further back (run) keep their own extra pull-back.
            // delta = wanted distance - the walk camera's current distance (boom length minus its sit X, config 1).
            var delta = 0f;
            if (OptF("camera_native_pullback", 1f) > 0f)
            {
                var walk = typeof(R3rdPersonCamera).GetProperty("FreeCameraStateConfigs_1")?.GetValue(cam);
                if (walk != null
                    && walk.GetType().GetProperty("StateFreeCameraSitOffsetMin")?.GetValue(walk) is Vector3 wmin
                    && walk.GetType().GetProperty("MinFreeCameraDistance")?.GetValue(walk) is float wdist)
                {
                    var current = wdist - wmin.X;
                    var wanted = CombatBack(cam, i);
                    if (current > 50f && current < 1500f && wanted > current)
                    {
                        delta = wanted - current;
                    }
                }
            }

            foreach (var n in NativeConfigs())
            {
                var cfg = typeof(R3rdPersonCamera).GetProperty($"FreeCameraStateConfigs_{n}")?.GetValue(cam);
                if (cfg == null)
                {
                    continue;
                }

                var entry = (byte*)basePtr + CfgBase + CfgStride * n;
                foreach (var (name, off) in s_sitFields)
                {
                    if (cfg.GetType().GetProperty(name)?.GetValue(cfg) is not Vector3 want)
                    {
                        continue;
                    }

                    var f = (float*)(entry + off);
                    if (f[0] != want.X || f[1] != want.Y || f[2] != want.Z)
                    {
                        skipped++; // memory does not hold what the SDK reports: leave it alone
                        continue;
                    }

                    if (want == Vector3.Zero)
                    {
                        continue; // unused slot (e.g. a state without a 4:3 variant): leave it alone
                    }

                    if (f[1] != 0f)
                    {
                        f[1] = 0f; // shoulder offset only; the distance goes into the boom below, which the game collides
                        written++;
                    }
                }

                // The game traces for walls along the boom (MinFreeCameraDistance .. MaxFreeCameraDistance); the sit offset is added after
                // that trace. So the combat distance is added to the boom: the game's own collision then covers all of it.
                // Layout in the entry (from the raw CamScan dump): Min distance +0x44, Max distance +0x48 (checked against the SDK copy
                // before writing).
                if (delta > 0f
                    && cfg.GetType().GetProperty("MinFreeCameraDistance")?.GetValue(cfg) is float dmin
                    && cfg.GetType().GetProperty("MaxFreeCameraDistance")?.GetValue(cfg) is float dmax)
                {
                    var d = (float*)(entry + 0x44);
                    if (d[0] == dmin && d[1] == dmax)
                    {
                        d[0] = dmin + delta;
                        d[1] = dmax + delta;
                        boomed++;
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }

            if (boomed > 0 && skipped == 0)
            {
                s_nativeBoomOk = true;
            }

            ModLog.Write($"NativeCenter P{i + 1}: camera 0x{(long)basePtr:x}: zeroed {written} shoulder offsets, lengthened {boomed} booms by {delta:0.#}, {skipped} skipped (layout mismatch)");
        }
        catch (Exception e)
        {
            s_nativeFailed = true;
            ModLog.Write($"NativeCenter disabled after error: {e.GetType().Name}: {e.Message}");
        }
    }

    // ---- Camera collision ------------------------------------------------------------------------
    // The pull-back above moves the camera behind the game's own (collision-checked) position, so it can end up inside walls and
    // props. Trace from the pivot to the wanted spot against world geometry only (no actors) and stop short of whatever is hit.
    // Snaps in at once, eases back out so it does not pop at corners.
    // [options] camera_collision = true, camera_collision_margin = 18 (units kept between camera and the surface),
    // camera_collision_recover = 0.12 (fraction of the gap closed per frame when the way clears)
    private static readonly float[] s_collFrac = { 1f, 1f, 1f, 1f };
    private static bool s_collFailed;
    private static int s_collLogs;

    private static float OptF(string key, float def)
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue(key, out var v))
            {
                return Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // default
        }
        return def;
    }

    private static Vector3 ClampToWorld(Pawn pawn, Vector3 pivot, Vector3 wanted, int i)
    {
        // On until the natively lengthened boom (NativeCenter) is confirmed working; set camera_collision = false to test without it.
        if (s_collFailed || OptF("camera_collision", 1f) <= 0f)
        {
            return wanted;
        }

        try
        {
            var span = wanted - pivot;
            var len = span.Length();
            if (len < 1f)
            {
                return wanted;
            }

            var margin = OptF("camera_collision_margin", 18f);
            var ext = new Vector3(8f, 8f, 8f);
            var hit = pawn.Trace(out var hitLoc, out var hitNormal, wanted, pivot, false, ext, out _, 0);
            var frac = 1f;
            if (hit != null)
            {
                var hitDist = (hitLoc - pivot).Length();
                frac = Math.Clamp((hitDist - margin) / len, 0.05f, 1f);
                if (s_collLogs < 12 && frac < 0.98f)
                {
                    s_collLogs++;
                    ModLog.Write($"CamCollision P{i + 1}: blocked by {hit.GetType().Name} at {hitDist:0.#}/{len:0.#}");
                }
            }

            var cur = s_collFrac[i];
            if (frac < cur)
            {
                cur = frac;
            }
            else
            {
                cur += (frac - cur) * Math.Clamp(OptF("camera_collision_recover", 0.12f), 0.01f, 1f);
            }
            s_collFrac[i] = cur;

            return pivot + span * cur;
        }
        catch (Exception e)
        {
            s_collFailed = true;
            ModLog.Write($"CamCollision disabled after error: {e.GetType().Name}: {e.Message}");
            return wanted;
        }
    }

    private static void Fail(string where, Exception e)
    {
        if (!s_failed)
        {
            s_failed = true;
            ModLog.Write($"AspectFix disabled after error in {where}: {e.GetType().Name}: {e.Message}");
        }
    }

    // True only when the screen is split: 2 or more players, in game, letterboxing off.
    private static bool IsActive()
    {
        var inst = global::Etkramer.SplitScreen.SplitScreen.Instance;
        if (inst == null || inst.UseLetterboxing)
        {
            return false;
        }

        // The menus are one full-screen view however many players have joined: leave the game's own camera alone there.
        // (2026-12-26, user: the menu background zoomed in as soon as a player count was picked. bConstrainAspectRatio
        // makes the game read the camera's FOV differently, even at the same 16:9 shape.)
        if (global::Etkramer.SplitScreen.SplitScreen.InFrontend)
        {
            return false;
        }

        var n = Game.GetEngine().GamePlayers.Count;
        return n == 2 || (n >= 3 && OptF("multiplayer_aspect_fix", 1f) > 0f);
    }

    private static bool Multiplayer => Game.GetEngine().GamePlayers.Count >= 3;

    // Multiplayer FOV scale for a pane: wider than the screen -> wider view in proportion (same height as a full-screen
    // view); as wide or narrower -> the game's own FOV.
    private static float WideFovScale(float paneAspect)
    {
        if (OptF("multiplayer_wide_fov", 1f) <= 0f || s_fullAspect <= 0.01f || paneAspect <= s_fullAspect + Tolerance)
        {
            return 1f;
        }
        return paneAspect / s_fullAspect * WideExtra;
    }

    // Extra zoom-out for a wide multiplayer pane (P1's with 3 players) on top of its proportional widening: 1 = the same
    // height as a full-screen view, 1.15 = a little more of the scene. [options] multiplayer_wide_fov_extra; Page Up /
    // Page Down change it live in multiplayer, Home resets it.
    private static float s_wideExtra = -1f;

    private static float ConfigWideExtra() => Math.Clamp(OptF("multiplayer_wide_fov_extra", 1.15f), 0.5f, 2f);

    private static float WideExtra => s_wideExtra > 0f ? s_wideExtra : (s_wideExtra = ConfigWideExtra());

    private static bool TryGetPaneAspect(LocalPlayer player, out float aspect)
    {
        aspect = 0f;

        var viewportSize = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out viewportSize);

        var w = player.Size.X * viewportSize.X;
        var h = player.Size.Y * viewportSize.Y;
        if (w < 1f || h < 1f)
        {
            return false;
        }

        aspect = w / h;
        return true;
    }

    private static void TickApply()
    {
        if (s_failed)
        {
            return;
        }

        var engine = Game.GetEngine();

        // Not our layout (1 player, 3-4 players, or letterboxed 16:9 panes): put P1's camera back.
        if (!IsActive())
        {
            if (s_saved && engine.GamePlayers.Count > 0)
            {
                var cam0 = engine.GamePlayers[0]?.Actor?.PlayerCamera;
                if (cam0 != null)
                {
                    cam0.DefaultAspectRatio = s_origDefault;
                    cam0.ConstrainedAspectRatio = s_origConstrained;
                    cam0.ViewTarget.AspectRatio = s_origViewTarget;
                    cam0.bConstrainAspectRatio = s_origConstrainFlag;
                    if (cam0 is R3rdPersonCamera tp0)
                    {
                        tp0.LoadedAspectRatio = s_origLoaded;
                    }

                    ModLog.Write(
                        $"AspectFix: restored P1 camera (Default {s_origDefault:0.###}, Constrained {s_origConstrained:0.###}, ViewTarget {s_origViewTarget:0.###}, Loaded {s_origLoaded:0.###})"
                    );
                    s_saved = false;
                    Array.Clear(s_lastWritten);
                    Array.Clear(s_lastLog);
                }
            }
            return;
        }

        for (var i = 0; i < engine.GamePlayers.Count && i < 4; i++)
        {
            var player = engine.GamePlayers[i];
            var cam = player?.Actor?.PlayerCamera;
            if (player == null || cam == null || !TryGetPaneAspect(player, out var aspect))
            {
                continue;
            }

            // Remember P1's untouched camera values the first time (before we write anything).
            if (!s_saved)
            {
                if (i != 0)
                {
                    continue;
                }

                s_origDefault = cam.DefaultAspectRatio;
                s_origConstrained = cam.ConstrainedAspectRatio;
                s_origViewTarget = cam.ViewTarget.AspectRatio;
                s_origLoaded = cam is R3rdPersonCamera tp ? tp.LoadedAspectRatio : s_origDefault;
                s_origConstrainFlag = cam.bConstrainAspectRatio;
                s_saved = true;
                ModLog.Write($"AspectFix: original camera values -> {Describe(cam)}");
            }

            ApplyTo(cam, i, aspect, "tick");

            // 2026-12-24: third-person cameras get their FOV in UpdateCameraRedirect; any other camera (cutscenes) only needs
            // the narrow-pane correction, so it shows the same height as before.
            if (cam is not R3rdPersonCamera)
            {
                ApplyFov(cam, i, 1f, NarrowFactor(aspect));
            }

            var msg = $"AspectFix P{i + 1}: pane aspect {aspect:0.###}{(Multiplayer ? $" (multiplayer, FOV x{WideFovScale(aspect):0.##})" : "")} -> after write: {Describe(cam)}";
            if (msg != s_lastLog[i])
            {
                s_lastLog[i] = msg;
                ModLog.Write(msg);
            }
        }
    }

    private static void ApplyTo(Camera cam, int i, float aspect, string source)
    {
        var size = new Vector2();
        Game.GetGameViewportClient().GetViewportSize(out size);
        s_fullAspect = size.Y > 1f ? size.X / size.Y : 0f;

        cam.DefaultAspectRatio = Sync("Default", i, 0, cam.DefaultAspectRatio, s_origDefault, aspect, source);
        cam.ConstrainedAspectRatio = Sync("Constrained", i, 1, cam.ConstrainedAspectRatio, s_origConstrained, aspect, source);
        cam.ViewTarget.AspectRatio = Sync("ViewTarget", i, 2, cam.ViewTarget.AspectRatio, s_origViewTarget, aspect, source);

        if (cam is R3rdPersonCamera thirdPerson)
        {
            thirdPerson.LoadedAspectRatio = Sync("Loaded", i, 3, thirdPerson.LoadedAspectRatio, s_origLoaded, aspect, source);
        }

        // 2026-12-24 camera method (ported from City, from the group repo): the engine builds the projection from the whole
        // window's aspect unless bConstrainAspectRatio is set, and the game keeps clearing it, so the values above were
        // ignored and the image matrices had to be rescaled every frame (SplitScreenRendering, fix_projection). Forcing the
        // flag and the pane's aspect after every camera update makes the game build the right shape itself. Nothing is
        // cached, so a new camera after a game over or map load is fixed on its first frame.
        cam.bConstrainAspectRatio = true;
        cam.ConstrainedAspectRatio = aspect;
    }

    // The constrained projection keeps the horizontal FOV, the old matrix fix kept the vertical one for narrow panes (the
    // 2-player halves) and the horizontal one for wide panes. This factor (tan scale) gives a narrow pane the same view as
    // before, so fov_scale keeps its tuning: pane / screen for a pane narrower than the screen by the old 1.25 threshold.
    private static float NarrowFactor(float paneAspect) =>
        s_fullAspect > 0.01f && s_fullAspect > paneAspect * 1.25f ? paneAspect / s_fullAspect : 1f;

    // Returns the value that should be written: the pane's aspect, unless the current value looks
    // like a deliberate override. Also logs (a limited number of times) whenever the game has
    // changed a value since our last write, so we can see what is resetting what, and where.
    private static float Sync(string name, int i, int slot, float current, float original, float aspect, string source)
    {
        var last = s_lastWritten[i * 4 + slot];

        if (last > 0f && Math.Abs(current - last) > Tolerance && s_changeLogs < MaxChangeLogs)
        {
            s_changeLogs++;
            ModLog.Write(
                $"AspectFix [{source}] P{i + 1}: game changed {name} {last:0.###} -> {current:0.###} since our last write"
            );
        }

        // The game's own per-frame reset puts the full-screen aspect back; that is always ours to correct. (Comparing with the saved
        // original alone is not enough: after a script reload or map change the "original" can be read from a camera that already
        // holds our pane aspect, and the game's reset to 16:9 then looked like a deliberate override - stretched panes.)
        var ours =
            current <= 0.01f
            || Math.Abs(current - original) < Tolerance
            || Math.Abs(current - last) < Tolerance
            || (s_fullAspect > 0f && Math.Abs(current - s_fullAspect) < Tolerance);
        if (!ours)
        {
            return current;
        }

        s_lastWritten[i * 4 + slot] = aspect;
        return aspect;
    }

    private static string Describe(Camera cam)
    {
        var text =
            $"Default {cam.DefaultAspectRatio:0.###}, Constrained {cam.ConstrainedAspectRatio:0.###} "
            + $"(bConstrain={cam.bConstrainAspectRatio}), ViewTarget {cam.ViewTarget.AspectRatio:0.###}";

        if (cam is R3rdPersonCamera thirdPerson)
        {
            text += $", Loaded {thirdPerson.LoadedAspectRatio:0.###}";
        }

        return text;
    }
}
