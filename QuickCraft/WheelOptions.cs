using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace QuickCraft;

/// <summary>Which held stacks the wheel was built around (and the server must use).</summary>
public enum PinMode { None, Main, Offhand, Both }

/// <summary>One thing the wheel offers: a recipe, laid out from what the player carries.</summary>
public sealed class WheelOption
{
    public required Plan Plan;
    public required int RecipeIndex;
    public required ItemStack Output;
    public required string Name;
    /// <summary>What one craft takes, merged by kind: (stack with the total count, used as a tool).</summary>
    public required List<(ItemStack stack, bool tool)> Inputs;
    /// <summary>Identifies the option across refreshes (output + what it is made from).</summary>
    public required string Key;
    /// <summary>How many in a row the player can make (worked out when first hovered).</summary>
    public int? Repeats;
}

/// <summary>Builds the wheel's options from the player's hands and inventory (client).</summary>
public static class WheelOptions
{
    /// <summary>Recipes per held stack, for as long as the wheel is open (cleared on each open).</summary>
    private static readonly Dictionary<string, List<GridRecipe>> recipeCache = new();

    public static void ResetCache() => recipeCache.Clear();

    /// <summary>
    /// The options for what the player holds. With something in both hands, the recipes that use both; if there are
    /// none (or the offhand is off in the config), the ones that use the main hand; with only the offhand full, its own.
    /// </summary>
    public static List<WheelOption> Build(IPlayer player, QuickCraftConfig cfg, out PinMode mode, out List<Source> sources)
    {
        var main = player.InventoryManager.ActiveHotbarSlot;
        var off = cfg.UseOffhand ? player.Entity.LeftHandItemSlot : null;
        bool hasMain = main?.Itemstack != null, hasOff = off?.Itemstack != null;
        if (hasMain && hasOff)
        {
            var both = Build(player, cfg, true, true, out sources);
            if (both.Count > 0) { mode = PinMode.Both; return both; }
        }
        if (hasMain) { mode = PinMode.Main; return Build(player, cfg, true, false, out sources); }
        if (hasOff) { mode = PinMode.Offhand; return Build(player, cfg, false, true, out sources); }
        mode = PinMode.None;
        sources = new List<Source>();
        return new List<WheelOption>();
    }

    private static List<WheelOption> Build(IPlayer player, QuickCraftConfig cfg, bool pinMain, bool pinOff, out List<Source> sources)
    {
        var world = player.Entity.World;
        sources = Planner.Gather(player, cfg.IncludeBackpack, pinMain, pinOff);
        var pinned = sources.Where(s => s.Pinned).ToList();
        if (pinned.Count != (pinMain ? 1 : 0) + (pinOff ? 1 : 0)) return new List<WheelOption>(); // a held stack too hot to use

        IEnumerable<GridRecipe>? recipes = null;
        foreach (var p in pinned)
        {
            var r = Recipes(world, p.Stack);
            recipes = recipes == null ? r : recipes.Intersect<GridRecipe>(r, ReferenceEqualityComparer.Instance);
        }

        var options = new List<WheelOption>();
        var keys = new HashSet<string>();
        foreach (var recipe in recipes ?? Enumerable.Empty<GridRecipe>())
        {
            var plan = Planner.Make(player, recipe, sources, requirePins: true);
            if (plan?.Output == null) continue;
            int index = Planner.IndexOf(world, recipe);
            if (index < 0) continue;
            var inputs = Inputs(world, plan);
            string key = KeyOf(plan.Output) + "|" + string.Join(",", inputs.Select(i => KeyOf(i.stack) + "x" + i.stack.StackSize + (i.tool ? "t" : "")));
            if (!keys.Add(key)) continue;   // the same craft by another recipe
            options.Add(new WheelOption
            {
                Plan = plan, RecipeIndex = index, Output = plan.Output, Name = plan.Output.GetName(), Inputs = inputs, Key = key,
            });
        }
        options.Sort((a, b) =>
        {
            int c = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return c != 0 ? c : a.RecipeIndex.CompareTo(b.RecipeIndex);
        });
        return options;
    }

    private static List<GridRecipe> Recipes(IWorldAccessor world, ItemStack stack)
    {
        string key = KeyOf(stack);
        if (!recipeCache.TryGetValue(key, out var list))
            recipeCache[key] = list = Planner.RecipesUsing(world, stack);
        return list;
    }

    private static string KeyOf(ItemStack st) => $"{st.Class}:{st.Collectible.Code}:{st.Attributes?.ToJsonToken()}";

    /// <summary>What one craft takes, merged by kind, tools marked.</summary>
    private static List<(ItemStack stack, bool tool)> Inputs(IWorldAccessor world, Plan plan)
    {
        var list = new List<(ItemStack stack, bool tool)>();
        for (int i = 0; i < 9; i++)
        {
            if (plan.Src[i] is not { } s || plan.Ing[i] is not { } ing) continue;
            bool tool = !ing.ConsumeProperties.Consume;
            int at = list.FindIndex(e => e.tool == tool && e.stack.Equals(world, s.Stack, GlobalConstants.IgnoredStackAttributes));
            if (at >= 0)
            {
                list[at].stack.StackSize += plan.Qty[i];
                continue;
            }
            var st = s.Stack.Clone();
            st.StackSize = plan.Qty[i];
            list.Add((st, tool));
        }
        return list;
    }
}
