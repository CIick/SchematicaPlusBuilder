using System.Text;
using Vintagestory.API.Common;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// Groups block variants that are the same material and differ only in orientation, such as stairs facing different
    /// ways. Autobuild and the layer HUD both use this, so what counts as "the block you need" is the same in both.
    /// </summary>
    public static class BlockMaterial
    {
        /// <summary>
        /// Variant keys that only describe orientation. The placed orientation comes from the player's facing, not from
        /// the held item, so these are ignored when comparing materials.
        /// </summary>
        private static readonly HashSet<string> OrientationVariantKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "horizontalorientation", "verticalorientation", "orientation", "rotation", "rot",
            "side", "facing", "face", "dir", "direction", "axis", "updown", "v", "h", "cover"
        };

        /// <summary>
        /// A key that is equal for two blocks exactly when they are the same material: same domain, same first code
        /// part, the same variant keys, and the same values for every key that is not about orientation.
        /// </summary>
        public static string KeyOf(Block block)
        {
            ArgumentNullException.ThrowIfNull(block);

            if (block.Code == null)
            {
                return "#" + block.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            var variant = block.Variant;
            if (variant == null || variant.Count == 0)
            {
                return block.Code.ToString();
            }

            var key = new StringBuilder();
            key.Append(block.Code.Domain).Append(':').Append(block.FirstCodePart());

            var entries = new List<KeyValuePair<string, string>>(variant.Count);
            foreach (var entry in variant)
            {
                entries.Add(entry);
            }

            entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (var entry in entries)
            {
                key.Append('|').Append(entry.Key).Append('=');
                key.Append(OrientationVariantKeys.Contains(entry.Key) ? "*" : entry.Value);
            }

            return key.ToString();
        }

        /// <summary>Chiseled blocks are built with a chisel, not placed from the hand.</summary>
        public static bool IsChiseled(ProjectedBlock target)
        {
            return target.HasBlockEntityData && target.BlockCode.Contains("chiseled", StringComparison.Ordinal);
        }
    }
}
