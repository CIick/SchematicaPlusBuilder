using System.Globalization;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// HUD panel shown while Schematica Plus is in single-layer mode. It lists every block type the shown layer still
    /// needs, with the game's own item icon, the number still to place, and how many the player is carrying.
    /// </summary>
    public sealed class LayerMaterialsHud : HudElement
    {
        private const int MaxRows = 12;
        private const double IconSize = 28;
        private const double PanelWidth = 300;

        private static readonly double[] TitleColor = ColorUtil.Hex2Doubles("#f0e0b0");
        private static readonly double[] ShortColor = ColorUtil.Hex2Doubles("#ff8a80");
        private static readonly double[] EnoughColor = ColorUtil.Hex2Doubles("#a5d6a7");
        private static readonly double[] DoneColor = ColorUtil.Hex2Doubles("#a5d6a7");

        private readonly SchematicaBridge bridge;
        private readonly BuilderLog log;
        private string lastVisibilityReason = string.Empty;
        private readonly Dictionary<string, Block?> blockByCode = new Dictionary<string, Block?>(StringComparer.Ordinal);
        private string lastSignature = string.Empty;

        public LayerMaterialsHud(ICoreClientAPI capi, SchematicaBridge bridge, BuilderLog log)
            : base(capi)
        {
            this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>Whether the player wants the panel; toggled by a hotkey. It still only shows in single-layer mode.</summary>
        public bool Enabled { get; set; } = true;

        public override string ToggleKeyCombinationCode => null!;

        public override bool Focusable => false;

        /// <summary>Recounts the shown layer and redraws the panel if anything changed. Cheap enough to call twice a second.</summary>
        public void Refresh()
        {
            string? hideReason = null;
            int currentLayer = 0;
            int maxLayer = 0;
            IReadOnlyList<ProjectedBlock> projection = Array.Empty<ProjectedBlock>();
            if (!Enabled)
            {
                hideReason = "turned off with the toggle key";
            }
            else if (!bridge.TryGetLayerState(out bool singleLayer, out currentLayer, out maxLayer))
            {
                hideReason = "no schematic loaded";
            }
            else if (!singleLayer)
            {
                hideReason = "Schematica Plus is showing all layers";
            }
            else if (!bridge.TryGetProjection(out projection) || projection.Count == 0)
            {
                hideReason = "nothing is projected (no position set, or the layer is empty)";
            }

            if (hideReason != null)
            {
                LogVisibility("Layer panel hidden: " + hideReason + ".");
                Hide();
                return;
            }

            var needed = CountNeeded(projection);
            bool creative = capi.World.Player?.WorldData.CurrentGameMode == EnumGameMode.Creative;
            var carried = creative ? null : CountCarried();

            string signature = BuildSignature(currentLayer, maxLayer, needed, carried);
            if (signature != lastSignature || SingleComposer == null)
            {
                lastSignature = signature;
                Compose(currentLayer, maxLayer, needed, carried);
                log.Debug($"Layer panel: layer {currentLayer}/{maxLayer}, {needed.Sum(static n => n.Count)} blocks of {needed.Count} type(s) still needed"
                    + (needed.Count > 0 ? $"; most needed: {needed[0].Count} x {needed[0].Block.Code}." : "."));
            }

            if (!IsOpened())
            {
                TryOpen();
            }

            LogVisibility("Layer panel shown.");
        }

        private void LogVisibility(string message)
        {
            if (message != lastVisibilityReason)
            {
                lastVisibilityReason = message;
                log.Debug(message);
            }
        }

        public void Hide()
        {
            if (IsOpened())
            {
                TryClose();
            }
        }

        private List<NeededMaterial> CountNeeded(IReadOnlyList<ProjectedBlock> projection)
        {
            var accessor = capi.World.BlockAccessor;
            var byKey = new Dictionary<string, NeededMaterial>(StringComparer.Ordinal);
            var pos = new BlockPos(0, 0, 0);

            foreach (var target in projection)
            {
                var block = ResolveBlock(target.BlockCode);
                if (block == null || block.Id == 0)
                {
                    continue;
                }

                pos.Set(target.X, target.Y, target.Z);
                var existing = accessor.GetBlock(pos);
                if (existing?.Code != null && string.Equals(existing.Code.ToString(), target.BlockCode, StringComparison.Ordinal))
                {
                    continue;
                }

                // Chiseled blocks share a code but differ in shape, so keep each code apart instead of merging them.
                string key = BlockMaterial.IsChiseled(target) ? "chiseled|" + target.BlockCode : BlockMaterial.KeyOf(block);
                if (!byKey.TryGetValue(key, out var entry))
                {
                    entry = new NeededMaterial(key, block);
                    byKey[key] = entry;
                }

                entry.Count++;
            }

            var list = byKey.Values.ToList();
            list.Sort(static (a, b) => b.Count != a.Count ? b.Count.CompareTo(a.Count) : string.CompareOrdinal(a.Key, b.Key));
            return list;
        }

        /// <summary>Counts blocks in the hotbar and backpack, grouped by material.</summary>
        private Dictionary<string, int> CountCarried()
        {
            var carried = new Dictionary<string, int>(StringComparer.Ordinal);
            var inventoryManager = capi.World.Player?.InventoryManager;
            if (inventoryManager == null)
            {
                return carried;
            }

            foreach (string className in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
            {
                var inventory = inventoryManager.GetOwnInventory(className);
                if (inventory == null)
                {
                    continue;
                }

                foreach (var slot in inventory)
                {
                    var stack = slot?.Itemstack;
                    if (stack?.Class != EnumItemClass.Block || stack.Block == null)
                    {
                        continue;
                    }

                    string key = BlockMaterial.KeyOf(stack.Block);
                    carried[key] = carried.TryGetValue(key, out int count) ? count + stack.StackSize : stack.StackSize;
                }
            }

            return carried;
        }

        private void Compose(int currentLayer, int maxLayer, List<NeededMaterial> needed, Dictionary<string, int>? carried)
        {
            var font = CairoFont.WhiteSmallText();
            var components = new List<RichTextComponentBase>();

            int total = needed.Sum(static n => n.Count);
            string title = Lang.Get("schematicaplusbuilder:hud-title", currentLayer, maxLayer);
            string subtitle = total == 0
                ? Lang.Get("schematicaplusbuilder:hud-complete")
                : Lang.Get("schematicaplusbuilder:hud-needed", total);
            components.Add(new RichTextComponent(capi, title + "\n", CairoFont.WhiteSmallishText().WithColor(TitleColor)));
            components.Add(new RichTextComponent(capi, subtitle + "\n", total == 0 ? font.Clone().WithColor(DoneColor) : font));

            int shown = Math.Min(needed.Count, MaxRows);
            for (int i = 0; i < shown; i++)
            {
                var material = needed[i];
                var icon = new ItemstackTextComponent(capi, new ItemStack(material.Block), IconSize, 6, EnumFloat.Inline)
                {
                    ShowStacksize = false,
                    VerticalAlign = EnumVerticalAlign.Middle
                };
                components.Add(icon);

                string name = new ItemStack(material.Block).GetName();
                var line = new StringBuilder();
                line.Append(material.Count.ToString(CultureInfo.CurrentCulture)).Append(" × ").Append(name);

                var lineFont = font;
                if (carried != null)
                {
                    int have = carried.TryGetValue(material.Key, out int c) ? c : 0;
                    line.Append("  ").Append(Lang.Get("schematicaplusbuilder:hud-have", have));
                    lineFont = font.Clone().WithColor(have >= material.Count ? EnoughColor : ShortColor);
                }

                components.Add(new RichTextComponent(capi, line.ToString() + "\n", lineFont) { VerticalAlign = EnumVerticalAlign.Middle });
            }

            if (needed.Count > shown)
            {
                components.Add(new RichTextComponent(capi, Lang.Get("schematicaplusbuilder:hud-more", needed.Count - shown) + "\n", font));
            }

            var textBounds = ElementBounds.Fixed(0, 0, PanelWidth, 20);
            var backgroundBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding / 2);
            backgroundBounds.BothSizing = ElementSizing.FitToChildren;
            backgroundBounds.WithChildren(textBounds);

            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.RightMiddle)
                .WithFixedAlignmentOffset(-GuiStyle.DialogToScreenPadding, 0);

            SingleComposer?.Dispose();
            SingleComposer = capi.Gui
                .CreateCompo("schematicaplusbuilder-layerhud", dialogBounds)
                .AddShadedDialogBG(backgroundBounds, false, 3, 0.6f)
                .AddRichtext(components.ToArray(), textBounds, "materials")
                .Compose();
        }

        private static string BuildSignature(int currentLayer, int maxLayer, List<NeededMaterial> needed, Dictionary<string, int>? carried)
        {
            var signature = new StringBuilder();
            signature.Append(currentLayer).Append('/').Append(maxLayer).Append(carried == null ? "c" : "s");
            foreach (var material in needed)
            {
                signature.Append(';').Append(material.Key).Append('=').Append(material.Count);
                if (carried != null && carried.TryGetValue(material.Key, out int have))
                {
                    signature.Append('/').Append(have);
                }
            }

            return signature.ToString();
        }

        private Block? ResolveBlock(string code)
        {
            if (!blockByCode.TryGetValue(code, out var block))
            {
                block = capi.World.GetBlock(new AssetLocation(code));
                blockByCode[code] = block;
            }

            return block;
        }

        private sealed class NeededMaterial
        {
            public NeededMaterial(string key, Block block)
            {
                Key = key;
                Block = block;
            }

            public string Key { get; }

            public Block Block { get; }

            public int Count { get; set; }
        }
    }
}
