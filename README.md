# Quick Craft (Vintage Story 1.22.7)

Hold **R** (rebindable under Controls → "Quick craft wheel (hold)") and a crafting wheel opens around your cursor
with everything the item in your hand can be crafted into, using what you carry (hotbar, offhand, backpacks).

- **Both hands:** with something in the offhand too, the wheel shows only the recipes that use both items. If there
  are none, it falls back to the main hand's recipes, so a torch in the offhand doesn't get in the way.
- **Pick with the mouse:** point at a slice. The result shows large in the middle, and the ingredients and tools it
  uses show underneath along with how many times you can make it.
  - **Release R:** crafts the hovered recipe once and closes the wheel. Release with the cursor in the middle to cancel.
  - **Left-click:** crafts one and keeps the wheel open. **Shift-click / right-click:** crafts a stack's worth.
  - **Scroll:** next page, when there are more recipes than slices.
- Crafting goes through the game's own crafting grid code on the server. Tools wear as usual and stay in your hand,
  liquids are drawn from buckets, bowls are given back, and other mods' crafting hooks still run.

Install on the server **and** the client (the server does the crafting).

## Settings (`VintagestoryData/ModConfig/quickcraft.json`, client)

| Key | Default | |
|---|---|---|
| `ReleaseToCraft` | `true` | Releasing the key crafts the hovered recipe. Off: only clicks craft. |
| `UseOffhand` | `true` | Narrow the wheel to recipes using both hands. |
| `IncludeBackpack` | `true` | Use ingredients from the backpacks, not just the hotbar. |
| `SlicesPerPage` | `10` | 4–16 slices per page. |
| `WheelScale` | `1.0` | 0.6–1.6. |
| `Sounds` | `true` | Hover, page and craft sounds. |

## Building

See `CLAUDE.md`. In short: `build.bat` packages `Releases/quickcraft_<version>.zip`, and
`tools/devserver.ps1` boots a headless server and runs `/quickcraft selftest`.
