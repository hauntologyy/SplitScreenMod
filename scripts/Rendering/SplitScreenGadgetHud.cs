using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

// Arkham Origins port: P2 has no way to see which gadget is selected (the game's gadget wheel only follows P1's pad).
// After the game draws a player's HUD, draw a one-line gadget strip ("< prev   [ CURRENT ] (3/7)   next >") on P2's pane.
// The text comes from SplitScreenGadgets.P2HudText. Turn off with p2_gadget_hud = false in mod.toml.
[Script]
public sealed class SplitScreenGadgetHud : Script
{
    private static int s_logs;

    private static bool Enabled()
    {
        try
        {
            var opts = global::Etkramer.SplitScreen.SplitScreen.Instance?.Options;
            if (opts != null && opts.TryGetValue("p2_gadget_hud", out var v))
            {
                return Convert.ToBoolean(v);
            }
        }
        catch
        {
            // default below
        }
        return false;
    }

    [Redirect(typeof(RHUD), nameof(RHUD.PostRender))]
    private static void RHudPostRenderRedirect(RHUD self)
    {
        self.PostRender();

        try
        {
            if (!Enabled())
            {
                return;
            }

            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count < 2)
            {
                return;
            }

            // 2026-12-12 (user: generalise P2-only features): drawn on whichever extra player (P2-P4) owns this HUD
            var owner = self.PlayerOwner;
            var who = -1;
            for (var i = 1; i < engine.GamePlayers.Count && i < 4; i++)
            {
                if (owner != null && engine.GamePlayers[i]?.Actor is { } a && owner.Ptr == a.Ptr)
                {
                    who = i;
                }
            }
            if (who < 0)
            {
                return;
            }
            var p2 = engine.GamePlayers[who];
            var text = Characters.SplitScreenGadgets.HudText(who);

            var canvas = self.Canvas;
            var clipX = Convert.ToSingle(canvas.ClipX);
            var clipY = Convert.ToSingle(canvas.ClipY);

            var vp = new Vector2();
            Game.GetGameViewportClient().GetViewportSize(out vp);
            var paneX = p2.Origin.X * vp.X;
            var paneY = p2.Origin.Y * vp.Y;
            var paneW = p2.Size.X * vp.X;
            var paneH = p2.Size.Y * vp.Y;

            // Canvas is normally per-pane; if it spans the whole screen instead, offset into P2's pane.
            var fullScreenCanvas = clipX > vp.X * 0.9f && paneW < vp.X * 0.9f;
            var x = (fullScreenCanvas ? paneX : 0f) + (fullScreenCanvas ? paneW : clipX) * 0.04f;
            var y = (fullScreenCanvas ? paneY : 0f) + (fullScreenCanvas ? paneH : clipY) * 0.90f;

            // Offsets of P2's pane inside the canvas, and the pane size (canvas is normally per-pane).
            var ox = fullScreenCanvas ? paneX : 0f;
            var oy = fullScreenCanvas ? paneY : 0f;
            var cw = fullScreenCanvas ? paneW : clipX;
            var ch = fullScreenCanvas ? paneH : clipY;

            // Health (the game's own HUD only exists for P1): label + bar in the upper box under the compass.
            try
            {
                if (!SplitScreenHUD.HudActive(who) && p2.Actor.Pawn is RPawnPlayer pawn && pawn.IsValid)
                {
                    var hp = Math.Max(Convert.ToSingle(pawn.Health), 0f);
                    var max = Convert.ToSingle(pawn.HealthMax);
                    if (max <= 0f)
                    {
                        max = 100f;
                    }
                    var frac = Math.Clamp(hp / max, 0f, 1f);
                    var hx = ox + cw * 0.016f;
                    var hy = oy + ch * 0.142f;
                    var barW = cw * 0.235f;
                    var barH = ch * 0.016f;

                    // faux-bold label (two passes, 1px apart) so it reads larger
                    var label = new FString($"Health {hp:0}/{max:0}");
                    self.DrawShadowedText(hx, hy, label);
                    self.DrawShadowedText(hx + 1f, hy, label);

                    var tex = canvas.DefaultTexture;
                    if (tex != null)
                    {
                        var by = hy + ch * 0.026f;
                        canvas.SetPos(hx - 2f, by - 2f, 0f);
                        canvas.SetDrawColor(0, 0, 0, 200);
                        canvas.DrawRect(barW + 4f, barH + 4f, tex);
                        canvas.SetPos(hx, by, 0f);
                        if (frac > 0.5f) { canvas.SetDrawColor(60, 200, 80, 255); }
                        else if (frac > 0.25f) { canvas.SetDrawColor(230, 170, 40, 255); }
                        else { canvas.SetDrawColor(220, 50, 50, 255); }
                        canvas.DrawRect(Math.Max(barW * frac, 1f), barH, tex);
                        canvas.SetDrawColor(255, 255, 255, 255);
                    }
                }
            }
            catch
            {
                // no health readout
            }

            // Currently selected gadget name in the lower box.
            if (!string.IsNullOrEmpty(text))
            {
                var gx = ox + cw * 0.048f;
                var gy = oy + ch * 0.915f;
                var name = new FString(text);
                self.DrawShadowedText(gx, gy, name);
                self.DrawShadowedText(gx + 1f, gy, name);
            }

            if (s_logs++ < ModLog.Cap(3))
            {
                ModLog.Write($"GadgetHud: drew P{who + 1} health + gadget name (canvas clip=({clipX:0},{clipY:0}) pane=({paneW:0}x{paneH:0}) fullScreenCanvas={fullScreenCanvas})");
            }
        }
        catch (Exception e)
        {
            if (s_logs++ < ModLog.Cap(5))
            {
                ModLog.Write($"GadgetHud: failed: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
