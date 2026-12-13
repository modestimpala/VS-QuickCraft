using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace Craftwheel;

/// <summary>
/// The crafting wheel. Opens around the screen centre (where the freed cursor lands): one slice per recipe, the
/// hovered one popped out, its result large in the middle and its ingredients underneath. Drawn by hand (a Cairo
/// ring texture plus item renders) so it can animate; no composer.
/// </summary>
public class GuiDialogCraftwheel : GuiDialog
{
    private const float RefreshSeconds = 0.25f;
    private const float OpenSeconds = 0.13f;
    private const int RepeatCap = 99;

    private readonly CraftwheelModSystem mod;
    private CraftwheelConfig Cfg => mod.Config;

    private List<WheelOption> options = new();
    private List<Source> sources = new();
    private PinMode mode;
    private long signature;
    private int page;
    /// <summary>Slice under the cursor on this page, or -1.</summary>
    private int hovered = -1;
    private float refreshIn, forceIn, openT, pulse;
    private bool closing;

    private LoadedTexture ringTex;
    private int ringHovered = -2, ringSlices = -1, ringPage = -1, ringPages = -1;
    private readonly Dictionary<string, (string text, LoadedTexture tex)> texts = new();
    private readonly float[] hoverAnim = new float[16];

    public GuiDialogCraftwheel(ICoreClientAPI capi, CraftwheelModSystem mod) : base(capi)
    {
        this.mod = mod;
        ringTex = new LoadedTexture(capi);
    }

    public override string ToggleKeyCombinationCode => null!;
    public override bool PrefersUngrabbedMouse => true;
    public override EnumDialogType DialogType => EnumDialogType.Dialog;
    public override double DrawOrder => 0.25;

    // ------------------------------------------------------------------ geometry (screen pixels)

    private double S => GuiElement.scaled(1) * Cfg.WheelScale;
    private double Outer => 165 * S;
    private double Inner => 62 * S;
    private double Pop => 12 * S;
    private double DeadZone => 30 * S;
    private double Cx => capi.Render.FrameWidth / 2.0;
    private double Cy => capi.Render.FrameHeight / 2.0;

    private int PerPage => Cfg.SlicesPerPage;
    private int Pages => Math.Max(1, (options.Count + PerPage - 1) / PerPage);
    private int OnPage => Math.Clamp(options.Count - page * PerPage, 0, PerPage);

    private WheelOption? Hovered => hovered >= 0 && page * PerPage + hovered < options.Count ? options[page * PerPage + hovered] : null;

    // ------------------------------------------------------------------ open / close

    public void Open()
    {
        WheelOptions.ResetCache();
        page = 0;
        hovered = -1;
        openT = 0;
        pulse = 0;
        closing = false;
        Array.Clear(hoverAnim);
        Rebuild(force: true);
        TryOpen();
        if (Cfg.Sounds) capi.Gui.PlaySound("menubutton_wood", false, 0.25f);
    }

    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        hovered = -1;
        closing = false;
    }

    /// <summary>The hotkey was let go: craft what is under the cursor (if so configured) and close.</summary>
    internal void OnHotKeyReleased()
    {
        if (!IsOpened() || closing) return;
        closing = true;
        if (Cfg.ReleaseToCraft && Hovered is { } opt) Craft(opt, stack: false);
        TryClose();
    }

    internal void OnCraftResult(CraftResult res)
    {
        if (!IsOpened()) return;
        refreshIn = Math.Min(refreshIn, 0.08f);   // the slot updates arrive about now
    }

    // ------------------------------------------------------------------ model

    private void Rebuild(bool force = false)
    {
        var player = capi.World.Player;
        if (player?.Entity == null) return;
        // Re-plan when a carried stack changed; and now and then regardless, for changes made in place (wear).
        long sig = Planner.Signature(player, Cfg.IncludeBackpack);
        forceIn -= RefreshSeconds;
        if (!force && sig == signature && forceIn > 0) return;
        signature = sig;
        forceIn = 2f;

        options = WheelOptions.Build(player, Cfg, out mode, out sources);
        page = Math.Clamp(page, 0, Pages - 1);
    }

    private void Craft(WheelOption opt, bool stack)
    {
        int times = 1;
        if (stack)
        {
            var player = capi.World.Player;
            opt.Repeats ??= Planner.CountRepeats(player, opt.Plan.Recipe, sources, RepeatCap);
            int per = Math.Max(1, opt.Output.StackSize);
            int fit = Math.Max(1, opt.Output.Collectible.MaxStackSize / per);
            times = Math.Clamp(Math.Min(opt.Repeats.Value, fit), 1, CraftExecutor.MaxTimes);
        }
        if (mod.RequestCraft(opt, mode, times))
        {
            pulse = 1;
            refreshIn = 0.15f;
        }
    }

    // ------------------------------------------------------------------ input

    private int BoundMouseButton => mod.BoundKey >= KeyCombination.MouseStart ? mod.BoundKey - KeyCombination.MouseStart : -1;

    private bool ShiftHeld => capi.Input.KeyboardKeyStateRaw[(int)GlKeys.ShiftLeft] || capi.Input.KeyboardKeyStateRaw[(int)GlKeys.ShiftRight];

    public override void OnMouseDown(MouseEvent args)
    {
        args.Handled = true;
        if ((int)args.Button == BoundMouseButton) return;
        if (Hovered is not { } opt) return;
        if (args.Button == EnumMouseButton.Left) Craft(opt, stack: ShiftHeld);
        else if (args.Button == EnumMouseButton.Right) Craft(opt, stack: true);
    }

    public override void OnMouseUp(MouseEvent args)
    {
        args.Handled = true;
        if ((int)args.Button == BoundMouseButton) OnHotKeyReleased();
    }

    public override void OnMouseMove(MouseEvent args) => args.Handled = true;

    /// <summary>The wheel turns pages. Fed from the client's MouseWheelMove event: dialogs only get wheel events
    /// over their composers, and this one has none.</summary>
    internal void OnWheel(MouseWheelEventArgs args)
    {
        if (!IsOpened()) return;
        args.SetHandled(true);   // not the hotbar
        if (Pages <= 1 || args.delta == 0) return;
        page = ((page - Math.Sign(args.delta)) % Pages + Pages) % Pages;
        Array.Clear(hoverAnim);
        if (Cfg.Sounds) capi.Gui.PlaySound("menubutton_press", false, 0.3f);
    }

    /// <summary>Keyboard bindings: the key's state, in case its release went to someone else.</summary>
    private void PollRelease()
    {
        int key = mod.BoundKey;
        var state = capi.Input.KeyboardKeyStateRaw;
        if (key >= 0 && key < KeyCombination.MouseStart && key < state.Length && !state[key]) OnHotKeyReleased();
    }

    private void UpdateHover()
    {
        int n = OnPage, before = hovered;
        double dx = capi.Input.MouseX - Cx, dy = capi.Input.MouseY - Cy;
        if (n == 0 || dx * dx + dy * dy < DeadZone * DeadZone) hovered = -1;
        else
        {
            double step = 2 * Math.PI / n;
            double ang = Math.Atan2(dy, dx) + Math.PI / 2;
            ang = (ang % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
            hovered = (int)Math.Floor((ang + step / 2) / step) % n;
        }
        if (hovered != before && hovered >= 0 && Cfg.Sounds) capi.Gui.PlaySound("tick", false, 0.35f);
    }

    // ------------------------------------------------------------------ render

    public override void OnRenderGUI(float deltaTime)
    {
        float dt = Math.Min(deltaTime, 0.1f);
        PollRelease();
        if (!IsOpened()) return;

        refreshIn -= dt;
        if (refreshIn <= 0)
        {
            refreshIn = RefreshSeconds;
            Rebuild();
        }

        UpdateHover();
        openT = Math.Min(1, openT + dt / OpenSeconds);
        pulse = Math.Max(0, pulse - dt * 4);
        float ease = 1 - MathF.Pow(1 - openT, 3);
        float grow = 0.86f + 0.14f * ease;
        float alpha = ease;

        int n = OnPage;
        if (ringHovered != hovered || ringSlices != n || ringPage != page || ringPages != Pages) RedrawRing();

        double cx = Cx, cy = Cy;
        double size = ringTex.Width * grow;
        capi.Render.Render2DTexturePremultipliedAlpha(ringTex.TextureId, cx - size / 2, cy - size / 2, size, size, 50, new Vec4f(alpha, alpha, alpha, alpha));

        int white = ColorUtil.ColorFromRgba(255, 255, 255, (int)(255 * alpha));

        // the slices' results
        double step = n > 0 ? 2 * Math.PI / n : 0;
        for (int i = 0; i < n; i++)
        {
            ref float h = ref hoverAnim[i];
            h += ((i == hovered ? 1 : 0) - h) * Math.Min(1, dt * 18);
            var opt = options[page * PerPage + i];
            double ang = -Math.PI / 2 + i * step;
            double r = ((Inner + Outer) / 2 + Pop * 0.5 * h) * grow;
            float icon = (float)(26 * S * (1 + 0.25 * h) * grow);
            Draw(opt.Output, cx + Math.Cos(ang) * r, cy + Math.Sin(ang) * r, 100, icon, white, true, false, true);
        }

        // the middle: the hovered result, else what is held
        if (Hovered is { } hov)
        {
            float big = (float)(34 * S * grow * (1 + 0.12f * pulse));
            Draw(hov.Output, cx, cy - 4 * S, 100, big, white, true, false, true);
        }
        else
        {
            var p = capi.World.Player;
            var main = mode is PinMode.Main or PinMode.Both ? p?.InventoryManager.ActiveHotbarSlot?.Itemstack : null;
            var off = mode is PinMode.Offhand or PinMode.Both ? p?.Entity?.LeftHandItemSlot?.Itemstack : null;
            if (main == null && off == null) main = p?.InventoryManager.ActiveHotbarSlot?.Itemstack;
            if (main != null && off != null)
            {
                Draw(main, cx - 17 * S, cy - 4 * S, 100, (float)(22 * S * grow), white, true, false, false);
                Draw(off, cx + 19 * S, cy + 4 * S, 100, (float)(17 * S * grow), white, true, false, false);
            }
            else if ((main ?? off) is { } held)
                Draw(held, cx, cy - 4 * S, 100, (float)(26 * S * grow), white, true, false, false);
        }

        RenderTexts(cx, cy, grow, alpha);
    }

    private void RenderTexts(double cx, double cy, float grow, float alpha)
    {
        var col = new Vec4f(alpha, alpha, alpha, alpha);
        double top = cy - (Outer + Pop + 8 * S) * grow;
        double below = cy + (Outer + Pop + 10 * S) * grow;
        var hov = Hovered;

        // title above the wheel
        var title = Text("title", TitleText(hov), TitleFont());
        Blit(title, cx - title.Width / 2.0, top - title.Height, col);

        // under it: the ingredients, then a line about them, then the controls
        double y = below;
        if (hov != null && hov.Inputs.Count > 0)
        {
            double gap = 40 * S, toolGap = 16 * S;
            var used = hov.Inputs.Where(i => !i.tool).ToList();
            var tools = hov.Inputs.Where(i => i.tool).ToList();
            double width = (used.Count + tools.Count - 1) * gap + (used.Count > 0 && tools.Count > 0 ? toolGap : 0);
            double x = cx - width / 2;
            int white = ColorUtil.ColorFromRgba(255, 255, 255, (int)(255 * alpha));
            foreach (var (st, _) in used) { Draw(st, x, y + 16 * S, 100, (float)(17 * S), white, true, false, true); x += gap; }
            if (used.Count > 0 && tools.Count > 0) x += toolGap;
            foreach (var (st, _) in tools) { Draw(st, x, y + 16 * S, 100, (float)(17 * S), white, true, false, false); x += gap; }
            y += 38 * S;
        }

        var sub = Text("sub", SubText(hov), SubFont());
        Blit(sub, cx - sub.Width / 2.0, y, col);
        y += sub.Height + 2 * S;

        var hint = Text("hint", HintText(), HintFont());
        Blit(hint, cx - hint.Width / 2.0, y, col);
    }

    private readonly DummySlot drawSlot = new();

    /// <summary>An item render centred on (x, y).</summary>
    private void Draw(ItemStack stack, double x, double y, double z, float size, int color, bool shading, bool rotate, bool showCount)
    {
        drawSlot.Itemstack = stack;
        capi.Render.RenderItemstackToGui(drawSlot, x, y, z, size, color, shading, rotate, showCount);
        drawSlot.Itemstack = null;
    }

    private string TitleText(WheelOption? hov)
    {
        if (hov != null) return hov.Name;
        var p = capi.World.Player;
        var main = p?.InventoryManager.ActiveHotbarSlot?.Itemstack;
        var off = p?.Entity?.LeftHandItemSlot?.Itemstack;
        string held = mode switch
        {
            PinMode.Both => $"{main?.GetName()} + {off?.GetName()}",
            PinMode.Offhand => off?.GetName() ?? "",
            _ => main?.GetName() ?? "",
        };
        if (main == null && off == null) return Lang.Get("craftwheel:empty-hands");
        if (options.Count == 0) return Lang.Get("craftwheel:nothing", held.Length > 0 ? held : main?.GetName() ?? "");
        return held;
    }

    private string SubText(WheelOption? hov)
    {
        if (hov != null)
        {
            hov.Repeats ??= Planner.CountRepeats(capi.World.Player, hov.Plan.Recipe, sources, RepeatCap);
            string makes = hov.Output.StackSize > 1 ? Lang.Get("craftwheel:makes", hov.Output.StackSize) + "  ·  " : "";
            string times = hov.Repeats >= RepeatCap ? RepeatCap + "+" : hov.Repeats.ToString()!;
            string tools = string.Join(", ", hov.Inputs.Where(i => i.tool).Select(i => i.stack.GetName()));
            return makes + Lang.Get("craftwheel:can-craft", times) + (tools.Length > 0 ? "  ·  " + Lang.Get("craftwheel:uses-tool", tools) : "");
        }
        if (options.Count == 0) return mode == PinMode.None ? "" : Lang.Get("craftwheel:nothing-sub");
        string count = Lang.Get("craftwheel:recipes", options.Count);
        return Pages > 1 ? count + "  ·  " + Lang.Get("craftwheel:page", page + 1, Pages) : count;
    }

    private string HintText()
    {
        if (options.Count == 0) return Lang.Get("craftwheel:hint-close");
        string h = Cfg.ReleaseToCraft ? Lang.Get("craftwheel:hint-release") : Lang.Get("craftwheel:hint-click");
        return Pages > 1 ? h + "  ·  " + Lang.Get("craftwheel:hint-wheel") : h;
    }

    private static readonly double[] Stroke = { 0, 0, 0, 0.85 };
    private static CairoFont TitleFont() => CairoFont.WhiteMediumText().WithStroke(Stroke, 2).WithWeight(FontWeight.Bold);
    private static CairoFont SubFont() => CairoFont.WhiteSmallText().WithColor(ColorUtil.Hex2Doubles("#e9ddce", 1)).WithStroke(Stroke, 1.5);
    private static CairoFont HintFont() => CairoFont.WhiteDetailText().WithColor(ColorUtil.Hex2Doubles("#bfae95", 0.9)).WithStroke(Stroke, 1.5);

    private LoadedTexture Text(string key, string text, CairoFont font)
    {
        if (texts.TryGetValue(key, out var e) && e.text == text) return e.tex;
        var tex = e.tex ?? new LoadedTexture(capi);
        capi.Gui.TextTexture.GenOrUpdateTextTexture(text.Length == 0 ? " " : text, font, ref tex);
        texts[key] = (text, tex);
        return tex;
    }

    private void Blit(LoadedTexture tex, double x, double y, Vec4f color) =>
        capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId, Math.Round(x), Math.Round(y), tex.Width, tex.Height, 60, color);

    // ------------------------------------------------------------------ the ring (Cairo)

    private static Color C(string hex, double a)
    {
        var d = ColorUtil.Hex2Doubles(hex, a);
        return new Color(d[0], d[1], d[2], d[3]);
    }

    private void RedrawRing()
    {
        int n = OnPage, pages = Pages;
        double s = S, outer = Outer, inner = Inner, pop = Pop, margin = 10 * s;
        int size = (int)Math.Ceiling(2 * (outer + pop + margin));
        using var surface = new ImageSurface(Format.Argb32, size, size);
        using var ctx = new Context(surface);
        double c = size / 2.0;
        const double Tau = 2 * Math.PI;

        // soft shadow under the wheel
        using (var sh = new RadialGradient(c, c, inner * 0.8, c, c, outer + pop + margin))
        {
            sh.AddColorStop(0, new Color(0, 0, 0, 0.32));
            sh.AddColorStop(0.82, new Color(0, 0, 0, 0.22));
            sh.AddColorStop(1, new Color(0, 0, 0, 0));
            ctx.SetSource(sh);
            ctx.Arc(c, c, outer + pop + margin, 0, Tau);
            ctx.Fill();
        }

        int slices = Math.Max(1, n);
        double step = Tau / slices, gap = 3 * s;
        for (int i = 0; i < slices; i++)
        {
            bool hot = n > 0 && i == hovered;
            double ro = hot ? outer + pop : outer, ri = hot ? inner + pop * 0.3 : inner;
            double a0 = -Math.PI / 2 + (i - 0.5) * step, a1 = a0 + step;
            ctx.NewPath();
            if (slices == 1)
            {
                ctx.FillRule = FillRule.EvenOdd;
                ctx.Arc(c, c, ro, 0, Tau);
                ctx.ClosePath();
                ctx.Arc(c, c, ri, 0, Tau);
                ctx.ClosePath();
            }
            else
            {
                ctx.FillRule = FillRule.Winding;
                ctx.Arc(c, c, ro, a0 + gap / (2 * ro), a1 - gap / (2 * ro));
                ctx.ArcNegative(c, c, ri, a1 - gap / (2 * ri), a0 + gap / (2 * ri));
                ctx.ClosePath();
            }
            using (var g = new RadialGradient(c, c, ri, c, c, ro))
            {
                if (hot)
                {
                    g.AddColorStop(0, C("#6e5232", 0.96));
                    g.AddColorStop(1, C("#c49a62", 0.96));
                }
                else if (n == 0)
                {
                    g.AddColorStop(0, C("#241d17", 0.7));
                    g.AddColorStop(1, C("#3a2f25", 0.7));
                }
                else
                {
                    g.AddColorStop(0, C("#2a221b", 0.88));
                    g.AddColorStop(1, C("#4a3c2e", 0.88));
                }
                ctx.SetSource(g);
                ctx.FillPreserve();
            }
            ctx.LineWidth = (hot ? 2 : 1.4) * s;
            ctx.SetSourceColor(hot ? C("#f1e0bf", 0.95) : C("#000000", 0.55));
            ctx.Stroke();

            if (!hot && n > 0)
            {
                // a faint highlight along the outer rim
                ctx.NewPath();
                ctx.Arc(c, c, ro - 2.5 * s, a0 + gap / ro, a1 - gap / ro);
                ctx.LineWidth = 1 * s;
                ctx.SetSourceColor(C("#a88b6c", 0.35));
                ctx.Stroke();
            }
        }
        ctx.FillRule = FillRule.Winding;

        // the hub
        double hub = inner - 8 * s;
        ctx.NewPath();
        ctx.Arc(c, c, hub, 0, Tau);
        using (var g = new RadialGradient(c, c - hub * 0.35, hub * 0.1, c, c, hub))
        {
            g.AddColorStop(0, C("#46392c", 0.97));
            g.AddColorStop(1, C("#1c1712", 0.97));
            ctx.SetSource(g);
            ctx.FillPreserve();
        }
        ctx.LineWidth = 1.6 * s;
        ctx.SetSourceColor(C("#a88b6c", 0.6));
        ctx.Stroke();

        // a notch on the hub pointing at the hovered slice
        if (n > 0 && hovered >= 0)
        {
            double ang = -Math.PI / 2 + hovered * step;
            double tip = hub + 6 * s, baseR = hub - 1 * s, half = 0.16;
            ctx.NewPath();
            ctx.MoveTo(c + Math.Cos(ang) * tip, c + Math.Sin(ang) * tip);
            ctx.LineTo(c + Math.Cos(ang - half) * baseR, c + Math.Sin(ang - half) * baseR);
            ctx.LineTo(c + Math.Cos(ang + half) * baseR, c + Math.Sin(ang + half) * baseR);
            ctx.ClosePath();
            ctx.SetSourceColor(C("#f1e0bf", 0.95));
            ctx.Fill();
        }

        // page dots along the bottom of the hub
        if (pages > 1)
        {
            int shown = Math.Min(pages, 9);
            for (int p = 0; p < shown; p++)
            {
                double x = c + (p - (shown - 1) / 2.0) * 9 * s, y = c + hub - 12 * s;
                ctx.NewPath();
                ctx.Arc(x, y, (p == page ? 2.8 : 2.2) * s, 0, Tau);
                ctx.SetSourceColor(p == page ? C("#f1e0bf", 0.95) : C("#a88b6c", 0.5));
                ctx.Fill();
            }
        }

        capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref ringTex);
        ringHovered = hovered;
        ringSlices = n;
        ringPage = page;
        ringPages = pages;
    }

    public override void Dispose()
    {
        base.Dispose();
        ringTex.Dispose();
        foreach (var (_, tex) in texts.Values) tex.Dispose();
        texts.Clear();
    }
}
