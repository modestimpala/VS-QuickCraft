using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace Craftwheel;

/// <summary>One stack the player carries that a craft may draw from.</summary>
public sealed class Source
{
    public required ItemSlot Slot;
    public required ItemStack Stack;
    /// <summary>A held stack the craft must use (the item in hand, and the offhand when it narrows the wheel).</summary>
    public bool Pinned;

    /// <summary>Items not yet given to a grid cell: in the plan being built, then across simulated repeats.</summary>
    public int Left;
    /// <summary>Simulated durability left; <see cref="int.MaxValue"/> when the stack has none.</summary>
    public int Durability = int.MaxValue;
    /// <summary>Simulated litres left in a liquid container; negative when it is not one.</summary>
    public float Litres = -1;

    public Source Copy() => new() { Slot = Slot, Stack = Stack, Pinned = Pinned, Left = Left, Durability = Durability, Litres = Litres };
}

/// <summary>A recipe laid out on a virtual 3x3 grid: which carried stack feeds each cell, and how much of it.</summary>
public sealed class Plan
{
    public required GridRecipe Recipe;
    public readonly Source?[] Src = new Source?[9];
    public readonly int[] Qty = new int[9];
    public readonly CraftingRecipeIngredient?[] Ing = new CraftingRecipeIngredient?[9];
    /// <summary>What the craft makes (as the grid previews it).</summary>
    public ItemStack? Output;
}

/// <summary>
/// Finds the grid recipes a held stack takes part in and lays each out from what the player carries. Runs on both
/// sides: the client for the wheel, the server again (from its own inventory) for the real craft.
/// </summary>
public static class Planner
{
    /// <summary>Backtracking budget per plan (cells x candidates); a plan that needs more is treated as not craftable.</summary>
    private const int MaxSteps = 4000;

    // ---------------------------------------------------------------- sources

    /// <summary>The stacks a wheel craft may use: hotbar, offhand and (optionally) the backpacks' contents.
    /// The bags themselves, the skill slot, and stacks too hot to touch are left out.</summary>
    public static List<Source> Gather(IPlayer player, bool includeBackpack, bool pinMain, bool pinOffhand)
    {
        var list = new List<Source>();
        var inv = player.InventoryManager;
        var world = player.Entity.World;
        var active = inv.ActiveHotbarSlot;
        var off = player.Entity.LeftHandItemSlot;

        void Add(ItemSlot? slot, bool pin)
        {
            var st = slot?.Itemstack;
            if (slot == null || st?.Collectible == null || st.StackSize <= 0) return;
            if (list.Any(s => s.Slot == slot)) return;
            if (TooHot(world, st)) return;
            var src = new Source { Slot = slot, Stack = st, Pinned = pin, Left = st.StackSize };
            if (st.Collectible.GetMaxDurability(st) > 0) src.Durability = st.Collectible.GetRemainingDurability(st);
            if (st.Collectible is BlockLiquidContainerBase lc) src.Litres = lc.GetCurrentLitres(st);
            list.Add(src);
        }

        // pinned first: candidates are tried in this order
        Add(active, pinMain);
        Add(off, pinOffhand);
        var hotbar = inv.GetOwnInventory(GlobalConstants.hotBarInvClassName);
        if (hotbar != null)
            for (int i = 0; i < Math.Min(10, hotbar.Count); i++) Add(hotbar[i], false);
        if (includeBackpack && inv.GetOwnInventory(GlobalConstants.backpackInvClassName) is { } bp)
            for (int i = 0; i < bp.Count; i++)
                if (bp[i] is not ItemSlotBackpack) Add(bp[i], false);
        return list;
    }

    /// <summary>Changes whenever a carried stack does (the client gets a new stack object for every slot update), so
    /// the wheel only re-plans when the inventory really changed.</summary>
    public static long Signature(IPlayer player, bool includeBackpack)
    {
        var inv = player.InventoryManager;
        long h = 17;
        void Mix(IInventory? i)
        {
            if (i == null) return;
            for (int k = 0; k < i.Count; k++)
            {
                var st = i[k]?.Itemstack;
                h = h * 31 + (st == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(st) * 7L + st.StackSize);
            }
        }
        Mix(inv.GetOwnInventory(GlobalConstants.hotBarInvClassName));
        if (includeBackpack) Mix(inv.GetOwnInventory(GlobalConstants.backpackInvClassName));
        return h * 31 + (inv.ActiveHotbarSlotNumber + 1);
    }

    public static bool TooHot(IWorldAccessor world, ItemStack st) =>
        st.Collectible.Attributes?.IsTrue("allowHotCrafting") != true
        && st.Collectible.GetTemperature(world, st) > GlobalConstants.TooHotToTouchTemperature;

    // ---------------------------------------------------------------- recipes

    /// <summary>Every enabled grid recipe with an ingredient the stack may stand for (a quick pre-filter: the
    /// plan checks each ingredient properly).</summary>
    public static List<GridRecipe> RecipesUsing(IWorldAccessor world, ItemStack stack)
    {
        var seen = new HashSet<GridRecipe>(ReferenceEqualityComparer.Instance);
        var list = new List<GridRecipe>();
        foreach (var kv in world.FastSearchRecipesByIngredient)
        {
            if (!kv.Key.SatisfiesAsIngredient(stack, false)) continue;
            foreach (var r in kv.Value)
                if (r is GridRecipe { Enabled: true } g && seen.Add(g)) list.Add(g);
        }
        return list;
    }

    private static List<GridRecipe>? indexed;
    private static Dictionary<GridRecipe, int>? index;

    /// <summary>A recipe's position in the world's grid recipe list: the same on client and server, as the server
    /// sends the list in order. -1 if absent.</summary>
    public static int IndexOf(IWorldAccessor world, GridRecipe recipe)
    {
        var all = world.GridRecipes;
        if (index == null || !ReferenceEquals(indexed, all) || index.Count != all.Count)
        {
            index = new Dictionary<GridRecipe, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < all.Count; i++) index.TryAdd(all[i], i);
            indexed = all;
        }
        return index.TryGetValue(recipe, out int at) ? at : -1;
    }

    public static void ClearCache() { index = null; indexed = null; }

    // ---------------------------------------------------------------- planning

    /// <summary>The recipe's cells on a 3x3 grid (shaped at the top left, shapeless in order); null if it cannot fit.</summary>
    public static List<(int cell, CraftingRecipeIngredient ing)>? Cells(GridRecipe r)
    {
        var ri = r.ResolvedIngredients;
        if (ri == null || r.Width > 3 || r.Height > 3 || r.Width * r.Height > ri.Length) return null;
        var cells = new List<(int, CraftingRecipeIngredient)>();
        if (r.Shapeless)
        {
            foreach (var ing in ri)
                if (ing != null) cells.Add((cells.Count, ing));
            if (cells.Count > 9) return null;
        }
        else
        {
            for (int row = 0; row < r.Height; row++)
                for (int col = 0; col < r.Width; col++)
                    if (ri[row * r.Width + col] is { } ing) cells.Add((row * 3 + col, ing));
        }
        return cells.Count == 0 ? null : cells;
    }

    /// <summary>How many of the stack one cell takes.</summary>
    private static int Need(CraftingRecipeIngredient ing) => Math.Max(1, ing.Quantity);

    private static JsonObject? LiquidProps(GridRecipe r, CraftingRecipeIngredient ing)
    {
        var p = ing.RecipeAttributes;
        if (p?.Exists != true || !p["requiresContent"].Exists) p = r.Attributes?["liquidContainerProps"];
        return p?.Exists == true && p["requiresContent"].Exists ? p : null;
    }

    /// <summary>Whether a carried stack can fill this cell at all (stack size aside).</summary>
    private static bool Fits(Source s, CraftingRecipeIngredient ing, GridRecipe r)
    {
        var st = s.Stack;
        if (!ing.SatisfiesAsIngredient(st, false)) return false;
        if (!st.Collectible.MatchesForCrafting(st, r, ing)) return false;
        // A liquid container is placed whole: a split would copy its contents.
        if (s.Litres >= 0 && st.StackSize != Need(ing)) return false;
        return true;
    }

    /// <summary>Whether a source still has what this cell takes, after simulated repeats.</summary>
    private static bool StillFits(Source s, CraftingRecipeIngredient ing, GridRecipe r)
    {
        if (s.Left < Need(ing)) return false;
        if (s.Durability <= 0) return false;
        if (s.Litres >= 0 && LiquidProps(r, ing) is { } lp && s.Litres + 1e-4 < lp["requiresLitres"].AsFloat()) return false;
        return true;
    }

    /// <summary>
    /// Lay the recipe out from the sources: every cell filled from one carried stack, every pinned stack used (when
    /// <paramref name="requirePins"/>), and, with <paramref name="verify"/>, checked and previewed exactly as the
    /// crafting grid would (<see cref="GridRecipe.Matches"/>, then <see cref="RecipeBase.GenerateOutputStack"/>).
    /// Leaves the sources' <see cref="Source.Left"/> as it found them. Null when the recipe can't be made.
    /// </summary>
    public static Plan? Make(IPlayer player, GridRecipe recipe, List<Source> sources, bool requirePins, bool verify = true)
    {
        var cells = Cells(recipe);
        if (cells == null) return null;

        var cand = new List<Source>[cells.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            var (_, ing) = cells[i];
            cand[i] = sources.Where(s => StillFits(s, ing, recipe) && Fits(s, ing, recipe)).ToList();
            if (cand[i].Count == 0) return null;
        }

        var pins = requirePins ? sources.Where(s => s.Pinned).ToList() : new List<Source>();
        foreach (var p in pins)
            if (!cand.Any(c => c.Contains(p))) return null;

        // most constrained cells first
        var order = Enumerable.Range(0, cells.Count).OrderBy(i => cand[i].Count).ToArray();
        var chosen = new Source?[cells.Count];
        var uses = new Dictionary<Source, int>(ReferenceEqualityComparer.Instance);
        int steps = 0;

        bool Assign(int k)
        {
            if (++steps > MaxSteps) return false;
            int pinsLeft = pins.Count(p => !uses.ContainsKey(p));
            if (pinsLeft > order.Length - k) return false;
            if (k == order.Length) return true;

            int c = order[k];
            var ing = cells[c].ing;
            int need = Need(ing);
            foreach (var s in Preference(c))
            {
                if (s.Left < need) continue;
                s.Left -= need;
                uses[s] = uses.GetValueOrDefault(s) + 1;
                chosen[c] = s;
                if (Assign(k + 1)) return true;
                s.Left += need;
                if (--uses[s] == 0) uses.Remove(s);
                chosen[c] = null;
            }
            return false;
        }

        // Sources already feeding a cell with the same ingredient first (three planks of one wood, not three woods),
        // then unused pinned stacks, then the rest in inventory order.
        IEnumerable<Source> Preference(int c)
        {
            var id = cells[c].ing.Id;
            var same = new List<Source>();
            for (int i = 0; i < cells.Count; i++)
                if (chosen[i] is { } s && cells[i].ing.Id == id && cand[c].Contains(s) && !same.Contains(s)) same.Add(s);
            foreach (var s in same) yield return s;
            foreach (var s in cand[c]) if (s.Pinned && !uses.ContainsKey(s) && !same.Contains(s)) yield return s;
            foreach (var s in cand[c]) if (!(s.Pinned && !uses.ContainsKey(s)) && !same.Contains(s)) yield return s;
        }

        bool ok = Assign(0);
        // restore what the search took
        for (int i = 0; i < cells.Count; i++)
            if (chosen[i] is { } s) s.Left += Need(cells[i].ing);
        if (!ok) return null;

        var plan = new Plan { Recipe = recipe };
        for (int i = 0; i < cells.Count; i++)
        {
            var (cell, ing) = cells[i];
            plan.Src[cell] = chosen[i];
            plan.Qty[cell] = Need(ing);
            plan.Ing[cell] = ing;
        }
        if (!verify) return plan;

        var grid = new InventoryCraftingGrid(GlobalConstants.craftingInvClassName, player.PlayerUID, player.Entity.Api);
        var slots = GridSlots(grid);
        for (int i = 0; i < 9; i++)
        {
            if (plan.Src[i] is not { } s) continue;
            var st = s.Stack.Clone();
            st.StackSize = plan.Qty[i];
            slots[i].Itemstack = st;
        }
        try
        {
            if (!recipe.Matches(player, player.Entity.World, slots, 3)) return null;
            recipe.GenerateOutputStack(slots, grid[9]);
        }
        catch (Exception e)
        {
            player.Entity.World.Logger.Warning("[craftwheel] Recipe {0} failed to preview: {1}", recipe.Name, e.Message);
            return null;
        }
        if (grid[9].Empty) return null;
        plan.Output = grid[9].Itemstack!.Clone();
        return plan;
    }

    public static ItemSlot[] GridSlots(InventoryCraftingGrid grid)
    {
        var slots = new ItemSlot[9];
        for (int i = 0; i < 9; i++) slots[i] = grid[i];
        return slots;
    }

    /// <summary>
    /// How many times in a row the recipe can be made from the sources (up to <paramref name="cap"/>), simulating what
    /// each craft uses up: consumed stacks, tool wear, liquid drawn from containers. The server re-plans every
    /// repeat against the real inventory, so this is only the wheel's estimate.
    /// </summary>
    public static int CountRepeats(IPlayer player, GridRecipe recipe, List<Source> sources, int cap)
    {
        var sim = sources.Select(s => s.Copy()).ToList();
        int n = 0;
        while (n < cap)
        {
            var plan = Make(player, recipe, sim, requirePins: n == 0, verify: false);
            if (plan == null) break;
            n++;
            for (int i = 0; i < 9; i++)
            {
                if (plan.Src[i] is not { } s || plan.Ing[i] is not { } ing) continue;
                var cp = ing.ConsumeProperties;
                if (s.Litres >= 0 && LiquidProps(recipe, ing) is { } lp && !lp.IsTrue("consumeContainer"))
                    s.Litres -= lp["requiresLitres"].AsFloat();
                else if (cp.Consume)
                    s.Left -= plan.Qty[i];
                else if (cp.DurabilityCost > 0 && s.Durability != int.MaxValue)
                {
                    s.Durability -= cp.DurabilityCost;
                    if (s.Durability <= 0 && !cp.BreakOnZeroDurability) s.Durability = 1;
                }
            }
        }
        return n;
    }
}
