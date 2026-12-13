using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Common;

namespace QuickCraft;

/// <summary>A slot that takes anything (the crafted stack lands here before it goes to the player). It stands in for
/// the player's cursor slot, but belongs to no inventory, so it answers the inventory's questions itself.</summary>
internal sealed class SinkSlot : DummySlot
{
    public SinkSlot() { StorageType = (EnumItemStorageFlags)int.MaxValue; }
    public override bool CanHold(ItemSlot sourceSlot) => sourceSlot?.Itemstack?.Collectible != null;
    public override bool CanTakeFrom(ItemSlot sourceSlot, EnumMergePriority priority = EnumMergePriority.AutoMerge) => sourceSlot?.Itemstack?.Collectible != null;
}

/// <summary>
/// Server: makes one planned craft through vanilla's own crafting grid code. The planned stacks move from the
/// player's slots into a private <see cref="InventoryCraftingGrid"/> for this player; its output slot is taken as a
/// click on the grid's output would be (so tool wear, liquid use, returned stacks, quality and other mods' hooks
/// on the grid all apply), then whatever is left in the cells goes back where it came from.
/// </summary>
public static class CraftExecutor
{
    public const int MaxTimes = 128;

    public static string OutputCode(GridRecipe r) => r.Output?.ResolvedItemStack?.Collectible?.Code?.ToString() ?? "";

    /// <summary>
    /// A client's request: plan from the player's own inventory and craft, up to <see cref="CraftRequest.Times"/>
    /// times. The first craft must use the held stack(s) the wheel was built around; repeats may use anything carried.
    /// Returns how many were made; <paramref name="error"/> says why the first one could not be.
    /// </summary>
    public static int Serve(ICoreAPI api, IPlayer player, CraftRequest req, out string error)
    {
        error = "";
        var world = player.Entity.World;
        if (req.RecipeIndex < 0 || req.RecipeIndex >= world.GridRecipes.Count) { error = "quickcraft:err-recipe"; return 0; }
        var recipe = world.GridRecipes[req.RecipeIndex];
        if (!recipe.Enabled || OutputCode(recipe) != req.OutputCode) { error = "quickcraft:err-recipe"; return 0; }

        int times = Math.Clamp(req.Times, 1, MaxTimes), made = 0, pins = (req.PinMain ? 1 : 0) + (req.PinOffhand ? 1 : 0);
        for (int i = 0; i < times; i++)
        {
            var sources = Planner.Gather(player, req.IncludeBackpack, req.PinMain, req.PinOffhand);
            if (i == 0 && System.Linq.Enumerable.Count(sources, s => s.Pinned) != pins) { error = "quickcraft:err-changed"; break; }
            var plan = Planner.Make(player, recipe, sources, requirePins: i == 0, verify: false);
            if (plan == null)
            {
                if (i == 0) error = "quickcraft:err-missing";
                break;
            }
            if (!Execute(api, player, plan, out string err))
            {
                if (i == 0) error = err;
                break;
            }
            made++;
        }
        return made;
    }

    /// <summary>Make the planned craft once. False (with a lang key) when it can't; nothing is lost then.
    /// <paramref name="api"/> is the server's (the grid finds the player through it).</summary>
    public static bool Execute(ICoreAPI api, IPlayer player, Plan plan, out string error)
    {
        error = "";
        var world = player.Entity.World;
        var recipe = plan.Recipe;
        var grid = new InventoryCraftingGrid(GlobalConstants.craftingInvClassName, player.PlayerUID, api);
        var cells = Planner.GridSlots(grid);
        var touched = new List<ItemSlot>();

        // 1. take the planned stacks out of the player's slots
        for (int i = 0; i < 9; i++)
        {
            if (plan.Src[i] is not { } src) continue;
            var slot = src.Slot;
            if (slot.Itemstack == null || slot.StackSize < plan.Qty[i] || !ReferenceEquals(slot.Itemstack, src.Stack))
            {
                ReturnLeftovers(world, player, plan, cells, touched);
                error = "quickcraft:err-changed";
                return false;
            }
            cells[i].Itemstack = slot.TakeOut(plan.Qty[i]);
            touched.Add(slot);
        }

        ItemStack? crafted = null;
        try
        {
            // 2. the grid's own check and output
            if (!recipe.Matches(player, world, cells, 3))
            {
                error = "quickcraft:err-nomatch";
            }
            else
            {
                grid.MatchingRecipe = recipe;
                recipe.GenerateOutputStack(cells, grid[9]);
                if (grid[9].Empty) error = "quickcraft:err-nomatch";
                else
                {
                    // 3. take the output as a click on it does: consumes the ingredients, fires onitemcrafted
                    var sink = new SinkSlot();
                    var op = new ItemStackMoveOperation(world, EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, grid[9].StackSize)
                    {
                        ActingPlayer = player,
                    };
                    grid.ActivateSlot(9, sink, ref op);
                    crafted = sink.Itemstack;
                    if (crafted == null || crafted.StackSize <= 0) { crafted = null; error = "quickcraft:err-nomatch"; }
                }
            }
        }
        catch (Exception e)
        {
            api.Logger.Error("[quickcraft] Crafting {0} for {1} failed: {2}", recipe.Name, player.PlayerName, e);
            error = "quickcraft:err-failed";
            crafted = null;
        }

        // 4. what is left in the cells (tools, containers, part stacks) goes back
        ReturnLeftovers(world, player, plan, cells, touched);
        grid[9].Itemstack = null;

        if (crafted == null) return false;

        // 5. the crafted stack to the player, the rest at their feet
        player.InventoryManager.TryGiveItemstack(crafted, true);
        if (crafted.StackSize > 0) world.SpawnItemEntity(crafted, player.Entity.Pos.XYZ.Add(0, 0.5, 0));
        return true;
    }

    private static void ReturnLeftovers(IWorldAccessor world, IPlayer player, Plan plan, ItemSlot[] cells, List<ItemSlot> touched)
    {
        for (int i = 0; i < 9; i++)
        {
            var left = cells[i].Itemstack;
            cells[i].Itemstack = null;
            if (left == null || left.StackSize <= 0) continue;
            var home = plan.Src[i]?.Slot;
            if (home != null)
            {
                if (home.Itemstack == null)
                {
                    home.Itemstack = left;
                    left = null;
                }
                else
                {
                    var from = new DummySlot(left);
                    from.TryPutInto(world, home, left.StackSize);
                    left = from.Itemstack;
                }
                if (!touched.Contains(home)) touched.Add(home);
            }
            if (left == null || left.StackSize <= 0) continue;
            player.InventoryManager.TryGiveItemstack(left, true);
            if (left.StackSize > 0) world.SpawnItemEntity(left, player.Entity.Pos.XYZ.Add(0, 0.5, 0));
        }
        foreach (var slot in touched) slot.MarkDirty();
    }
}
