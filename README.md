# Schematica Plus Builder

An addon for [Schematica Plus](https://github.com/Poyoanon/vs_schematica) (modid `rustmatica`, 1.0.1 or newer) for
Vintage Story.

Hold a block, press a key, and the block is placed where the projected schematic needs it. It always picks the
lowest spot it can place against, so the structure goes up from the ground and nothing ends up floating in mid-air.

## Requirements

- Vintage Story 1.22 or newer
- Schematica Plus `rustmatica` 1.0.1 or newer, built from the GitHub source, with a schematic loaded and its
  position set

The older `schematicaplus122` build (1.0.4 on the mod DB) uses a different mod id and lacks the EasyPlace API, so the
addon does not support it. Replace it with the GitHub build; saved schematics are stored in the same folder and carry
over.

Autobuild and the layer panel are client-side, so the server does not need the addon for them. Paste does need it on the server.

## Usage

1. Load a schematic in Schematica Plus and set its render position as usual.
2. Put the block you want to build with in your active hotbar slot.
3. Press `R` to place one block. Hold `R` to keep placing at the normal build rate.

You can rebind the key under Controls: "Schematica Plus Builder: place held block into schematic".

## Layer materials panel

When Schematica Plus is in single-layer mode (not "all layers"), a panel on the right of the screen lists what the
shown layer still needs:

- Each block type with its in-game icon, how many are still missing, and how many you are carrying in your hotbar and
  backpack. The line is green when you carry enough and red when you are short.
- Block types are grouped the same way autobuild matches them, so stairs facing different ways count as one material.
- Blocks that are already placed correctly are not counted. When everything is done the panel says "Layer complete".
- It shows the 12 most-needed types and a "+N more" line for the rest.
- In creative mode the carried counts are left out.

The panel updates twice a second and follows the layer as you change it with PageUp and PageDown. Press `Ctrl+L` to hide
or show it (rebindable under Controls). It disappears on its own when you switch Schematica Plus to all layers.

## Paste (creative)

`.sbuilder paste` places the whole loaded schematic at its projected position at once, like a WorldEdit import:

- Rotations and mirrors you applied in Schematica Plus are kept, and block entities (chests, chiseled blocks and so
  on) are restored.
- All layers are pasted, whatever the layer view shows.
- By default the schematic's whole box is cleared first, so the result matches the schematic exactly.
  `.sbuilder paste keep` keeps world blocks where the schematic has air.
- `.sbuilder undo` reverts the last paste. Repeat it to step further back.

Paste needs the `worldedit` privilege (a singleplayer world gives you every privilege) and needs this mod on the
server as well. In singleplayer it always is. Autobuild and the layer panel still work on servers that lack it.

## How it picks the spot

- It only targets positions in the projection that need the block you are holding. A block counts as a match even if
  only its orientation differs, for example stairs or logs facing another way.
- From those, it chooses the lowest position within reach. If several are at the same height, it chooses the nearest.
- It only places where a neighbouring block exists to place against. The block below is tried first, then the sides,
  then the block above.
- It only fills empty or replaceable spots, such as air, water or tall grass. A wrong block (shown red) has to be
  broken first.
- It follows the layer view: in single-layer mode it only builds the layer that is shown.

## Fair play

Placement goes through the game's normal block placement code, exactly like a right-click. The server applies its
usual checks to every block: reach, land claims, and the block's own placement rules. Items are consumed as usual.
The addon only chooses where the block goes. It never places anything you could not place by hand.

## Known limitations

- Orientable blocks (stairs, logs, slabs and so on) take the direction you are facing, as with a normal placement. If
  one comes out wrong it shows red in the projection; break it and place it again while facing the right way.
- Chiseled blocks are skipped, because they are built with a chisel, not placed from the hand.
- The addon reads the projection from Schematica Plus internals, which were checked against Schematica Plus 1.0.1. If a
  future version changes them, the addon reports that it is incompatible instead of guessing.

## Diagnostics and logs

- `.sbuilder` (or `.sbuilder status`) prints what the addon sees right now: whether Schematica Plus is connected, the
  layer mode, what you are holding, how many spots autobuild could fill and which one is next, and whether the layer
  panel is shown. The same line is written to `client-main.log`.
- `.sbuilder debug` toggles echoing the addon's debug lines in chat while you test.
- Log lines all start with `[Schematica Plus Builder]`. Startup, the connection to Schematica Plus and status output go
  to `VintagestoryData/Logs/client-main.log`. Each autobuild attempt, each refused placement and its reason, each
  placement, and layer panel changes go to `client-debug.log`.
- Errors inside the addon are caught and logged with a stack trace instead of crashing the game.

## Building

Requirements: .NET SDK 10 and a Vintage Story install.

Tell the build where the game is, either through the `VINTAGE_STORY` environment variable or by creating
`Properties/localSettings.props`:

```xml
<Project>
  <PropertyGroup>
    <GameDirectory>C:\Games\VintageStory</GameDirectory>
  </PropertyGroup>
</Project>
```

Then:

```powershell
dotnet build .\SchematicaPlusBuilder.csproj -c Release
```

The mod zip is written to `Releases/schematicaplusbuilder-<version>.zip`. Drop it into `VintagestoryData/Mods` next to
Schematica Plus.

## License

MIT. See [LICENSE](LICENSE).
