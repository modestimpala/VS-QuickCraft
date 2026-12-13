# Quick Craft

Vintage Story **1.22.7** code mod (C#, net10, mod id `quickcraft`): hold a hotkey for a radial crafting wheel of the
grid recipes the held item (and offhand item) take part in, crafted from what the player carries. Sibling of
`../VSHearth` (same toolchain and conventions; its `reference/` holds the 1.22.7 sources and decompiled engine).

## Layout
- `Planner.cs` (shared): sources (hotbar 0–9, offhand, backpack contents; not bags or hot stacks), candidate recipes via
  `world.FastSearchRecipesByIngredient`, backtracking layout on a virtual 3x3 grid, verify with `GridRecipe.Matches` +
  `GenerateOutputStack` on a private `InventoryCraftingGrid`, repeat-count simulation (consumption, tool wear, litres).
- `WheelOptions.cs` (client): pin mode (both hands → main → offhand), dedupe, sort by name.
- `CraftExecutor.cs` (server): `Serve` re-plans from the server's inventory per repeat; `Execute` moves stacks into a
  private `InventoryCraftingGrid` for the player and takes its output via `ActivateSlot` (vanilla consume path, so
  tool wear, liquids, returned stacks, `onitemcrafted` and other mods' grid patches apply), then returns leftovers.
- `GuiDialogQuickCraft.cs` (client): hand-drawn wheel (Cairo ring texture + item renders, no composer). Wheel events
  come from `capi.Event.MouseWheelMove`: dialogs only get wheel events over composer bounds.
- Recipes are identified by index in `world.GridRecipes` (same order on both sides) plus output code.

## Build & test (Windows toolchain, from WSL via `winbat`/`wincmd`)
- `winbat build.bat` → validate JSON, build, `Releases/quickcraft_<ver>.zip`. `--target=Deploy` → also into
  `devserver/Mods`; `--target=Install` → into `%APPDATA%\VintagestoryData\Mods` for client play-testing.
- `wincmd powershell -NoProfile -ExecutionPolicy Bypass -File tools\devserver.ps1` → headless server (data
  `devserver/`, port 42422), runs `/quickcraft version` + `/quickcraft selftest`; exit 0 = loaded and all checks passed.
- `/quickcraft selftest` uses a stand-in player (`TestPlayer`, DispatchProxy stubs) on real vanilla recipes: plain,
  tool, liquid, both hands, inventory changed under a plan, recipe indices. Keep it green; add a case with new behavior.
- The wheel UI itself is client-only: verify by playing (Install target).
- Game path defaults to `%APPDATA%\Vintagestory`; override with env `VSHEARTH_GAME`.
