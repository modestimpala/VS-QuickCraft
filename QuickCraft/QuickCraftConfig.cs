using System;

namespace QuickCraft;

/// <summary>Client settings, ModConfig/quickcraft.json (written with the defaults on first start).</summary>
public class QuickCraftConfig
{
    public const string FileName = "quickcraft.json";

    /// <summary>Releasing the hotkey over a recipe crafts it once. Off: only clicks craft; releasing just closes.</summary>
    public bool ReleaseToCraft { get; set; } = true;

    /// <summary>With something in the offhand too, show the recipes that use both hands (when there are any).</summary>
    public bool UseOffhand { get; set; } = true;

    /// <summary>Draw ingredients from the backpacks as well as the hotbar.</summary>
    public bool IncludeBackpack { get; set; } = true;

    /// <summary>Recipes on one page of the wheel (4–16); the mouse wheel turns the pages.</summary>
    public int SlicesPerPage { get; set; } = 10;

    /// <summary>Size of the wheel (0.6–1.6).</summary>
    public float WheelScale { get; set; } = 1f;

    /// <summary>Play the small UI sounds (hover, page, craft).</summary>
    public bool Sounds { get; set; } = true;

    public QuickCraftConfig Clamped()
    {
        SlicesPerPage = Math.Clamp(SlicesPerPage, 4, 16);
        WheelScale = Math.Clamp(WheelScale, 0.6f, 1.6f);
        return this;
    }
}
