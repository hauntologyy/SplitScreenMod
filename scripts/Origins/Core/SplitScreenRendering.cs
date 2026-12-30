using System.Runtime.InteropServices;
using BmSDK;

namespace Etkramer.SplitScreen.Rendering;

// ARKHAM ORIGINS PORT - fixes "Player 2 has no view at all".
//
// Cause (same as in Arkham City): the game's octree frustum-culling pass only fills in the visibility data of
// the FIRST view (Views[0]), so with two players the second pane has nothing to draw. Fix: let the game run its
// pass for view 0 as usual, then run it again for every other view, pointing the renderer's view array at that
// view for the duration of the call.
//
// Origins addresses (found by disassembling BatmanOrigins.exe, Steam build, TimeDateStamp 0x53597942):
//   FSceneRenderer::ProcessPrimitiveCulling   RVA 0x5E8880 (VA 0x9E8880)  thiscall, 4 stack args, ret 0x10,
//                                             recursive (Depth); called by the visibility pass at 0x9E8F70
//   FSceneRenderer.Views.Data                 +0x58     (City: +0x50)
//   FSceneRenderer.Views.Num                  +0x5C     (City: +0x54)
//   sizeof(FViewInfo)                         0x1870    (City: 6064; seen as "add edi, 0x1870" in the pass)
// The ViewFamily view count (City: +8) is only touched when it equals Views.Num, so a wrong guess is harmless.
[Script]
public sealed unsafe class SplitScreenRendering : Script
{
    private const int RvaProcessPrimitiveCulling = 0x5E8880;
    private const string CullingGuard = "6aff68????????64a1000000005083ec74";

    private const int ViewsDataOffset = 0x58;
    private const int ViewsArrayNumOffset = 0x5C;
    private const int FamilyViewCountOffset = 0x8;
    private const int ViewInfoStride = 0x1870;

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void ProcessPrimitiveCullingFn(
        IntPtr self,
        IntPtr primitives,
        int numPrimitives,
        byte validViews,
        int depth
    );

    private static DetourUtil.NativeHook<ProcessPrimitiveCullingFn>? s_hook;
    private static int s_cullLogs;

    // DIAGNOSTIC: press L in game (2 players) to log projection-like matrices and viewport-sized values
    // found inside each view's native struct. Used to find out why the pane image is squeezed.
    private static volatile bool s_dumpRequested;

    public override void OnKeyDown(Keys key)
    {
        // 2026-12-11: the End key that turned the projection fix off (the stretched view) is gone at the user's request;
        // the fix is always on (it only turns itself off after an error, which is logged).
        if (key == Keys.L)
        {
            s_dumpRequested = true;
            ModLog.Write("ViewDump: requested");
        }

        base.OnKeyDown(key);
    }


    // ---- Projection fix ---------------------------------------------------------------------
    // The ViewDump showed each view's native projection matrix is built with y/x = 1.778 (16:9) even
    // though the pane is 8:9, which squeezes the image horizontally. Here, just before the game culls
    // and renders, we scale the X axis of the projection so y/x equals the pane aspect, and apply the
    // same change to the matrices derived from it (view*projection etc., found numerically), so every
    // copy agrees. X is widened (never the Y range), so the game's own frustum culling stays valid.
    // Idempotent: a view whose projection already matches its pane is left alone.
    //
    // 2026-12-12 (3 players: P1's top pane is 32:9 and was stretched): panes WIDER than the projection are fixed the other
    // way, by scaling the Y axis (y' = pane * x). SplitScreenAspect already widens such a pane's FOV in proportion, so the
    // game builds a frustum that covers the wide view and more height; scaling Y only trims the height back, so the game's
    // own culling (built from the wider frustum) stays valid. Views are the players in order (P1, P2, P3, P4).
    private static volatile bool s_projFixEnabled = true;
    private static volatile bool s_paneValid;
    private static readonly float[] s_paneAspect = new float[4];
    private static int s_projLogs;

    // Offsets (inside each view's native struct) of the projection matrix and the matrices derived from it, found once by the
    // numeric scan in FixProjection and reused every frame afterwards.
    private sealed record ProjLayout(int ProjOffset, int[] Cols, int[] Rows); // Cols / Rows: matrices built from the projection
    private static readonly ProjLayout?[] s_projCache = new ProjLayout?[4];

    public override void OnTick()
    {
        try
        {
            var inst = global::Etkramer.SplitScreen.SplitScreen.Instance;
            var engine = Game.GetEngine();
            var n = engine.GamePlayers.Count;
            var mpOn = true;
            if (n >= 3 && inst != null && inst.Options.TryGetValue("multiplayer_aspect_fix", out var mpOpt))
            {
                mpOn = Convert.ToBoolean(mpOpt);
            }
            var ok = inst != null && !inst.UseLetterboxing && (n == 2 || (n >= 3 && n <= 4 && mpOn));
            if (ok)
            {
                s_players = n;
                var viewportSize = new System.Numerics.Vector2();
                Game.GetGameViewportClient().GetViewportSize(out viewportSize);
                for (var i = 0; i < n; i++)
                {
                    var pl = engine.GamePlayers[i];
                    var w = pl.Size.X * viewportSize.X;
                    var h = pl.Size.Y * viewportSize.Y;
                    if (w < 1f || h < 1f)
                    {
                        ok = false;
                        break;
                    }
                    s_paneAspect[i] = w / h;
                }

                if (inst!.Options.TryGetValue("fix_projection", out var opt) && !Convert.ToBoolean(opt))
                {
                    ok = false;
                }
            }
            s_paneValid = ok;
        }
        catch
        {
            s_paneValid = false;
        }

        base.OnTick();
    }

    private static unsafe bool IsProjLike(float* m) =>
        m[0] > 0.05f && m[0] < 20f && m[5] > 0.05f && m[5] < 20f
        && MathF.Abs(m[1]) < 1e-4f && MathF.Abs(m[4]) < 1e-4f
        && MathF.Abs(m[2]) < 1e-4f && MathF.Abs(m[3]) < 1e-4f
        && MathF.Abs(m[6]) < 1e-4f && MathF.Abs(m[7]) < 1e-4f
        && MathF.Abs(MathF.Abs(m[11]) - 1f) < 1e-3f;

    private static bool RowsRigid(float[,] a)
    {
        // rows 0..2: unit length, mutually orthogonal, and nothing in column 3
        for (var r = 0; r < 3; r++)
        {
            var len = MathF.Sqrt(a[r, 0] * a[r, 0] + a[r, 1] * a[r, 1] + a[r, 2] * a[r, 2]);
            if (!(MathF.Abs(len - 1f) < 0.03f) || !(MathF.Abs(a[r, 3]) < 0.01f))
            {
                return false;
            }
            for (var q = r + 1; q < 3; q++)
            {
                var dot = a[r, 0] * a[q, 0] + a[r, 1] * a[q, 1] + a[r, 2] * a[q, 2];
                if (!(MathF.Abs(dot) < 0.03f))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // X = V*P  ->  X*P^-1 = V is a rigid view matrix.
    private static unsafe bool IsViewTimesProj(float* X, float x, float y, float z, float w)
    {
        var a = new float[3, 4];
        for (var r = 0; r < 3; r++)
        {
            a[r, 0] = X[r * 4 + 0] / x;
            a[r, 1] = X[r * 4 + 1] / y;
            a[r, 2] = X[r * 4 + 3];
            a[r, 3] = (X[r * 4 + 2] - z * X[r * 4 + 3]) / w;
        }
        return RowsRigid(a);
    }

    // X = (V*P)^-1  ->  P*X = V^-1 is rigid.
    private static unsafe bool IsInvViewTimesProj(float* X, float x, float y, float z)
    {
        var a = new float[3, 4];
        for (var c = 0; c < 4; c++)
        {
            a[0, c] = x * X[0 * 4 + c];
            a[1, c] = y * X[1 * 4 + c];
            a[2, c] = z * X[2 * 4 + c] + X[3 * 4 + c];
        }
        return RowsRigid(a);
    }

    private static unsafe bool Finite16(float* m)
    {
        for (var i = 0; i < 16; i++)
        {
            if (!float.IsFinite(m[i]) || MathF.Abs(m[i]) > 1e8f)
            {
                return false;
            }
        }
        return true;
    }

    private static volatile int s_players;

    // Scale one axis (0 = X, 1 = Y) of the projection-derived matrices by k: column 'axis' of V*P-like matrices, row
    // 'axis' of their inverses.
    private static unsafe void ScaleAxis(byte* b, int[] cols, int[] rows, int axis, float k)
    {
        foreach (var o in cols)
        {
            var m = (float*)(b + o);
            for (var r = 0; r < 4; r++)
            {
                m[r * 4 + axis] *= k;
            }
        }
        foreach (var o in rows)
        {
            var m = (float*)(b + o);
            for (var c = 0; c < 4; c++)
            {
                m[axis * 4 + c] /= k;
            }
        }
    }

    // A pane wider than its projection (multiplayer's wide top pane): fix Y. Narrower (2-player halves): fix X.
    private static bool TooWide(float yx, float pane) => yx * 1.25f < pane;
    private static bool TooNarrow(float yx, float pane) => yx > pane * 1.25f;

    private static unsafe void FixProjection(byte* data, int count)
    {
        if (!s_projFixEnabled || !s_paneValid || count != s_players || count < 2 || count > 4)
        {
            return;
        }

        for (var v = 0; v < count; v++)
        {
            var b = data + (ViewInfoStride * v);
            var pane = s_paneAspect[v];
            if (pane < 0.05f)
            {
                continue;
            }

            // Fast path: the matrix layout inside the view struct never changes, so reuse the offsets found earlier instead of
            // rescanning the whole struct (and allocating) every frame.
            float* P = null;
            var cache = s_projCache[v];
            if (cache != null)
            {
                var cm = (float*)(b + cache.ProjOffset);
                if (IsProjLike(cm))
                {
                    var cyx = cm[5] / cm[0];
                    var narrow = TooNarrow(cyx, pane);
                    if (!narrow && !TooWide(cyx, pane))
                    {
                        continue; // already matches the pane
                    }
                    if (MathF.Abs(cm[14]) >= 1e-6f)
                    {
                        if (narrow)
                        {
                            ScaleAxis(b, cache.Cols, cache.Rows, 0, cm[5] / (pane * cm[0]));
                        }
                        else
                        {
                            ScaleAxis(b, cache.Cols, cache.Rows, 1, pane * cm[0] / cm[5]);
                        }
                        continue;
                    }
                }
                s_projCache[v] = null; // layout no longer matches: rescan below
            }

            var pOffset = -1;
            for (var o = 0; o + 64 <= ViewInfoStride; o += 4)
            {
                var m = (float*)(b + o);
                if (IsProjLike(m) && (TooNarrow(m[5] / m[0], pane) || TooWide(m[5] / m[0], pane)))
                {
                    P = m;
                    pOffset = o;
                    break;
                }
            }
            if (P == null)
            {
                continue; // already matches the pane (or not a split view)
            }

            float x = P[0], y = P[5], z = P[10], w = P[14];
            if (MathF.Abs(w) < 1e-6f)
            {
                continue;
            }
            var wide = TooWide(y / x, pane);
            var axis = wide ? 1 : 0;
            var k = wide ? pane * x / y : y / (pane * x); // narrow: x' = x * k; wide: y' = y * k; either way y'/x' == pane

            var cols = new List<int>();
            var rows = new List<int>();
            var lastEnd = -1;
            for (var o = 0; o + 64 <= ViewInfoStride; o += 4)
            {
                if (o < lastEnd)
                {
                    continue; // overlaps a matrix we already accepted
                }
                var m = (float*)(b + o);
                if (!Finite16(m))
                {
                    continue;
                }
                if (IsViewTimesProj(m, x, y, z, w))
                {
                    cols.Add(o);
                    lastEnd = o + 64;
                }
                else if (IsInvViewTimesProj(m, x, y, z))
                {
                    rows.Add(o);
                    lastEnd = o + 64;
                }
            }

            ScaleAxis(b, cols.ToArray(), rows.ToArray(), axis, k);

            s_projCache[v] = new ProjLayout(pOffset, cols.ToArray(), rows.ToArray());

            if (s_projLogs < 10)
            {
                s_projLogs++;
                ModLog.Write(
                    $"ProjFix v{v}: y/x {y / x:0.###} -> {pane:0.###} ({(wide ? "wide pane, y" : "x")} k={k:0.###}); scaled at [{string.Join(",", cols)}], inverse-fixed at [{string.Join(",", rows)}]"
                );
            }
        }
    }

    private static unsafe void DumpViews(byte* data, int count)
    {
        for (var v = 0; v < Math.Min(count, 2); v++)
        {
            var b = data + (ViewInfoStride * v);
            var lines = 0;
            ModLog.Write($"ViewDump: view {v} (of {count})");

            for (var o = 0; o + 64 <= ViewInfoStride && lines < 70; o += 4)
            {
                var m = (float*)(b + o);

                // Perspective-matrix shape: diagonal x/y scales, zeros around them, |m[2][3]| = 1.
                if (
                    m[0] > 0.05f && m[0] < 20f && m[5] > 0.05f && m[5] < 20f
                    && MathF.Abs(m[1]) < 1e-4f && MathF.Abs(m[4]) < 1e-4f
                    && MathF.Abs(m[2]) < 1e-4f && MathF.Abs(m[3]) < 1e-4f
                    && MathF.Abs(m[6]) < 1e-4f && MathF.Abs(m[7]) < 1e-4f
                    && MathF.Abs(MathF.Abs(m[11]) - 1f) < 1e-3f
                )
                {
                    lines++;
                    ModLog.Write(
                        $"ViewDump v{v} +{o}: PROJ-like m00={m[0]:0.####} m11={m[5]:0.####} m11/m00={m[5] / m[0]:0.###} m22={m[10]:0.####} m23={m[11]:0.####} m32={m[14]:0.####} m33={m[15]:0.####}"
                    );
                    continue;
                }

                var iv = *(int*)(b + o);
                if (iv == 1280 || iv == 1440 || iv == 2560 || iv == 720)
                {
                    lines++;
                    ModLog.Write($"ViewDump v{v} +{o}: int {iv}");
                    continue;
                }

                var f = m[0];
                if (MathF.Abs(f - 0.8889f) < 0.003f || MathF.Abs(f - 1.7778f) < 0.003f || MathF.Abs(f - 0.5f) < 1e-4f)
                {
                    lines++;
                    ModLog.Write($"ViewDump v{v} +{o}: float {f:0.####}");
                }
            }
        }

        ModLog.Write("ViewDump: end");
    }

    // A hot reload removes native hooks and then calls OnLoad, not Main (Main runs once at game start): hook again here.
    public override void OnLoad() => InstallHook();

    public override void Main()
    {
        InstallHook();
        base.Main();
    }

    private static void InstallHook()
    {
        try
        {
            if (!DetourUtil.BytesMatch(RvaProcessPrimitiveCulling, CullingGuard))
            {
                ModLog.Write("CullHook: code guard failed (different game build?): P2 will have no view");
            }
            else
            {
                s_hook = DetourUtil.Hook<ProcessPrimitiveCullingFn>(RvaProcessPrimitiveCulling, ProcessPrimitiveCullingDetour);
                ModLog.Write($"CullHook: ProcessPrimitiveCulling hooked at RVA 0x{RvaProcessPrimitiveCulling:X}");
            }
        }
        catch (Exception e)
        {
            ModLog.Write($"CullHook: install failed: {e.GetType().Name}: {e.Message}");
        }

    }

    private static void ProcessPrimitiveCullingDetour(
        IntPtr self,
        IntPtr primitives,
        int numPrimitives,
        byte validViews,
        int depth
    )
    {
        var hook = s_hook;
        if (hook == null)
        {
            return;
        }

        // Correct each view's projection aspect before anything is culled or drawn (fullscreen panes only).
        if (depth == 0)
        {
            try
            {
                var fixData = *(byte**)((byte*)self + ViewsDataOffset);
                var fixCount = *(int*)((byte*)self + ViewsArrayNumOffset);
                if (fixData != null && fixCount >= 2 && fixCount <= 4)
                {
                    FixProjection(fixData, fixCount);
                }
            }
            catch (Exception e)
            {
                s_projFixEnabled = false;
                ModLog.Write($"ProjFix disabled after error: {e.GetType().Name}: {e.Message}");
            }

        }

        // The game's own pass: handles view 0 only.
        hook.Original(self, primitives, numPrimitives, validViews, depth);

        // Only remap at the top level; recursive calls inherit the active view.
        if (depth > 0)
        {
            return;
        }

        var viewDataField = (byte**)((byte*)self + ViewsDataOffset);
        var viewCountField = (int*)((byte*)self + ViewsArrayNumOffset);
        var familyCountField = (int*)((byte*)self + FamilyViewCountOffset);

        var viewCount = *viewCountField;
        var originalViewData = *viewDataField;
        if (viewCount < 2 || viewCount > 4 || originalViewData == null)
        {
            return;
        }

        if (s_cullLogs < 3)
        {
            s_cullLogs++;
            ModLog.Write(
                $"CullHook: {viewCount} views, extra pass for views 1..{viewCount - 1} (family count field = {*familyCountField})"
            );
        }

        if (s_dumpRequested)
        {
            s_dumpRequested = false;
            try
            {
                DumpViews(originalViewData, viewCount);
            }
            catch (Exception e)
            {
                ModLog.Write($"ViewDump failed: {e.GetType().Name}: {e.Message}");
            }
        }

        var originalFamilyCount = *familyCountField;
        var touchFamily = originalFamilyCount == viewCount;

        try
        {
            for (var viewIndex = 1; viewIndex < viewCount; viewIndex++)
            {
                // Remap the current view into slot 0 for one pass through the original.
                *viewDataField = originalViewData + (ViewInfoStride * viewIndex);
                *viewCountField = 1;
                if (touchFamily)
                {
                    *familyCountField = 1;
                }

                hook.Original(self, primitives, numPrimitives, validViews, depth);
            }
        }
        finally
        {
            // Always put the real view array back.
            *viewDataField = originalViewData;
            *viewCountField = viewCount;
            if (touchFamily)
            {
                *familyCountField = originalFamilyCount;
            }
        }
    }
}
