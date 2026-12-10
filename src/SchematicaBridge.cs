using System.Collections;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace SchematicaPlusBuilder
{
    /// <summary>One block of the projected schematic, in world coordinates.</summary>
    public readonly record struct ProjectedBlock(int X, int Y, int Z, string BlockCode, bool HasBlockEntityData);

    /// <summary>
    /// Read-only view of Schematica Plus (modid "rustmatica") through reflection, so this addon needs no compile-time
    /// reference to it.
    /// </summary>
    /// <remarks>
    /// The projection (origin plus the blocks of the shown layer, or of all layers) is read from the renderer's own
    /// fields, because that is the only place that is always accurate: ".schem here" moves the origin without
    /// updating the public GUI state. Probing positions one by one through the EasyPlace API is avoided on purpose: in
    /// Schematica Plus, a lookup in a chunk with no schematic blocks switches its renderer into slow fallback mode.
    /// The public EasyPlace API is used only to refresh a ghost block after a placement.
    /// </remarks>
    public sealed class SchematicaBridge
    {
        private const string ModSystemTypeName = "Schematica.SchematicaModSystem";
        private const string EasyPlaceApiCacheKey = "rustmatica:easyplace-api";
        private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private readonly ICoreClientAPI capi;
        private readonly BuilderLog log;
        private string? lastLoggedFailure;

        private object? modSystem;
        private object? renderer;
        private FieldInfo? originField;
        private FieldInfo? blocksField;
        private FieldInfo? versionField;
        private PropertyInfo? xProperty;
        private PropertyInfo? yProperty;
        private PropertyInfo? zProperty;
        private PropertyInfo? codeProperty;
        private PropertyInfo? blockEntityDataProperty;
        private MethodInfo? notifyMethod;
        private object? easyPlaceApi;

        private object? cachedBlocksList;
        private long cachedVersion = long.MinValue;
        private BlockPos? cachedOrigin;
        private ProjectedBlock[] cachedBlocks = Array.Empty<ProjectedBlock>();

        public SchematicaBridge(ICoreClientAPI capi, BuilderLog log)
        {
            this.capi = capi ?? throw new ArgumentNullException(nameof(capi));
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>Why the last <see cref="TryGetProjection"/> call failed: a missing or incompatible Schematica Plus.</summary>
        public string? IncompatibilityReason { get; private set; }

        /// <summary>
        /// Gets the blocks of the current projection in world coordinates. Returns false only when Schematica Plus is
        /// missing or incompatible; an empty list means nothing is projected.
        /// </summary>
        public bool TryGetProjection(out IReadOnlyList<ProjectedBlock> blocks)
        {
            blocks = Array.Empty<ProjectedBlock>();
            if (!EnsureBound())
            {
                return false;
            }

            var origin = originField!.GetValue(renderer) as BlockPos;
            var list = blocksField!.GetValue(renderer) as IEnumerable;
            if (origin == null || list == null)
            {
                return true;
            }

            long version = versionField != null ? Convert.ToInt64(versionField.GetValue(renderer), System.Globalization.CultureInfo.InvariantCulture) : long.MinValue;
            bool unchanged = ReferenceEquals(list, cachedBlocksList)
                && version == cachedVersion
                && cachedOrigin != null
                && cachedOrigin.Equals(origin);
            if (!unchanged && !Snapshot(origin, list, version))
            {
                return false;
            }

            blocks = cachedBlocks;
            return true;
        }

        /// <summary>
        /// Reads the layer view: whether a single layer is shown, which one, and the top layer index. Returns false when
        /// Schematica Plus is missing or nothing is loaded.
        /// </summary>
        public bool TryGetLayerState(out bool singleLayer, out int currentLayer, out int maxLayer)
        {
            singleLayer = false;
            currentLayer = 0;
            maxLayer = 0;
            if (!EnsureBound())
            {
                return false;
            }

            var schematic = modSystem!.GetType().GetProperty("CurrentSchematic")?.GetValue(modSystem);
            if (schematic == null)
            {
                return false;
            }

            var rendererType = renderer!.GetType();
            singleLayer = rendererType.GetProperty("ShowAllLayers")?.GetValue(renderer) is false;
            currentLayer = rendererType.GetProperty("CurrentLayer")?.GetValue(renderer) is int layer ? layer : 0;
            maxLayer = schematic.GetType().GetProperty("MaxY")?.GetValue(schematic) is int maxY ? maxY : 0;
            return true;
        }

        /// <summary>
        /// Copies the whole loaded schematic, with the rotations and mirrors applied in Schematica Plus, into a vanilla
        /// <see cref="BlockSchematic"/>, and gets the world position of its minimum corner. All layers are exported,
        /// whatever the layer view shows. Returns false with a reason the player can read when there is nothing to copy.
        /// </summary>
        public bool TryExportSchematic(out BlockSchematic? schematic, out BlockPos? origin, out string? error)
        {
            schematic = null;
            origin = null;
            if (!EnsureBound())
            {
                error = "Schematica Plus is not available: " + IncompatibilityReason;
                return false;
            }

            var source = modSystem!.GetType().GetProperty("CurrentSchematic")?.GetValue(modSystem);
            origin = (originField!.GetValue(renderer) as BlockPos)?.Copy();
            if (source == null || origin == null)
            {
                error = "no schematic is being projected. Load one in Schematica Plus and set its position first.";
                return false;
            }

            var type = source.GetType();
            int sizeX = type.GetProperty("SizeX")?.GetValue(source) is int x ? x : 0;
            int sizeY = type.GetProperty("SizeY")?.GetValue(source) is int y ? y : 0;
            int sizeZ = type.GetProperty("SizeZ")?.GetValue(source) is int z ? z : 0;
            if (type.GetProperty("Blocks")?.GetValue(source) is not IEnumerable blocks
                || type.GetProperty("BlockCodes")?.GetValue(source) is not IDictionary<int, AssetLocation> blockCodes)
            {
                error = "Schematica Plus's schematic type has changed, so it cannot be copied.";
                return false;
            }

            // Vanilla packs each coordinate into 10 bits.
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0 || sizeX > 1024 || sizeY > 1024 || sizeZ > 1024)
            {
                error = $"the schematic size {sizeX}x{sizeY}x{sizeZ} cannot be pasted (each side must be 1 to 1024 blocks).";
                return false;
            }

            var result = new BlockSchematic
            {
                GameVersion = GameVersion.ShortGameVersion,
                SizeX = sizeX,
                SizeY = sizeY,
                SizeZ = sizeZ,
            };

            // All codes, not only those of placed blocks: block entities such as chiseled blocks refer to them by id.
            foreach (var pair in blockCodes)
            {
                result.BlockCodes[pair.Key] = pair.Value;
            }

            if (type.GetProperty("ItemCodes")?.GetValue(source) is IDictionary<int, AssetLocation> itemCodes)
            {
                foreach (var pair in itemCodes)
                {
                    result.ItemCodes[pair.Key] = pair.Value;
                }
            }

            PropertyInfo? px = null, py = null, pz = null, pid = null, pcode = null, pdata = null;
            foreach (var item in blocks)
            {
                if (item == null)
                {
                    continue;
                }

                if (px == null)
                {
                    var itemType = item.GetType();
                    px = itemType.GetProperty("X");
                    py = itemType.GetProperty("Y");
                    pz = itemType.GetProperty("Z");
                    pid = itemType.GetProperty("BlockId");
                    pcode = itemType.GetProperty("BlockCode");
                    pdata = itemType.GetProperty("BlockEntityData");
                    if (px == null || py == null || pz == null || pid == null || pcode == null)
                    {
                        error = "Schematica Plus's schematic block type has changed, so it cannot be copied.";
                        return false;
                    }
                }

                int bx = (int)px.GetValue(item)!;
                int by = (int)py!.GetValue(item)!;
                int bz = (int)pz!.GetValue(item)!;
                int id = (int)pid!.GetValue(item)!;
                string code = pcode!.GetValue(item) as string ?? string.Empty;
                if (id == 0 || code.Length == 0 || code == "unknown")
                {
                    continue;
                }

                uint index = (uint)bx | ((uint)bz << 10) | ((uint)by << 20);
                result.BlockCodes[id] = new AssetLocation(code);
                result.Indices.Add(index);
                result.BlockIds.Add(id);

                // Schematica Plus keeps the vanilla Ascii85 block entity string, as UTF-8 bytes.
                if (pdata?.GetValue(item) is ReadOnlyMemory<byte> data && !data.IsEmpty)
                {
                    result.BlockEntities[index] = System.Text.Encoding.UTF8.GetString(data.Span);
                }
            }

            if (result.Indices.Count == 0)
            {
                error = "the loaded schematic has no blocks.";
                return false;
            }

            schematic = result;
            error = null;
            return true;
        }

        /// <summary>Asks Schematica Plus to rebuild the ghost at <paramref name="pos"/> soon, so it reflects the placement.</summary>
        public void NotifyPlaced(BlockPos pos)
        {
            ArgumentNullException.ThrowIfNull(pos);

            if (notifyMethod == null || easyPlaceApi == null)
            {
                easyPlaceApi = capi.ObjectCache.TryGetValue(EasyPlaceApiCacheKey, out var api) ? api : null;
                notifyMethod = easyPlaceApi?.GetType().GetMethod("NotifyPlacementAttempt", new[] { typeof(BlockPos), typeof(int) });
            }

            // 250 ms is the shortest hold Schematica Plus accepts; it also queues the chunk for a rebuild.
            notifyMethod?.Invoke(easyPlaceApi, new object[] { pos, 250 });
        }

        private bool Snapshot(BlockPos origin, IEnumerable list, long version)
        {
            var snapshot = new List<ProjectedBlock>();
            foreach (var item in list)
            {
                if (item == null)
                {
                    continue;
                }

                if (xProperty == null)
                {
                    var type = item.GetType();
                    xProperty = type.GetProperty("X");
                    yProperty = type.GetProperty("Y");
                    zProperty = type.GetProperty("Z");
                    codeProperty = type.GetProperty("BlockCode");
                    blockEntityDataProperty = type.GetProperty("BlockEntityData");
                    if (xProperty == null || yProperty == null || zProperty == null || codeProperty == null)
                    {
                        xProperty = null;
                        return Fail("its schematic block type has changed");
                    }
                }

                bool hasBlockEntityData = blockEntityDataProperty?.GetValue(item) is ReadOnlyMemory<byte> data && !data.IsEmpty;
                snapshot.Add(new ProjectedBlock(
                    origin.X + (int)xProperty.GetValue(item)!,
                    origin.Y + (int)yProperty!.GetValue(item)!,
                    origin.Z + (int)zProperty!.GetValue(item)!,
                    codeProperty!.GetValue(item) as string ?? string.Empty,
                    hasBlockEntityData));
            }

            cachedBlocksList = list;
            cachedVersion = version;
            cachedOrigin = origin.Copy();
            cachedBlocks = snapshot.ToArray();
            log.Debug($"Projection snapshot: {cachedBlocks.Length} blocks, origin {origin}, projection version {version}.");
            return true;
        }

        private bool EnsureBound()
        {
            if (renderer != null)
            {
                return true;
            }

            var foundModSystem = capi.ModLoader.GetModSystem(ModSystemTypeName);
            if (foundModSystem == null)
            {
                return Fail("Schematica Plus is not loaded");
            }

            var rendererObject = foundModSystem.GetType().GetProperty("Renderer")?.GetValue(foundModSystem);
            if (rendererObject == null)
            {
                return Fail("its renderer was not found");
            }

            var type = rendererObject.GetType();
            originField = type.GetField("currentOrigin", InstanceAny);
            blocksField = type.GetField("currentBlocks", InstanceAny);
            versionField = type.GetField("projectionVersion", InstanceAny);
            if (originField == null || blocksField == null)
            {
                return Fail("its renderer no longer exposes the projection");
            }

            modSystem = foundModSystem;
            renderer = rendererObject;
            IncompatibilityReason = null;
            lastLoggedFailure = null;
            var info = foundModSystem.Mod?.Info;
            log.Notification($"Connected to Schematica Plus ({info?.ModID ?? "?"} {info?.Version ?? "?"}); ghost refresh API {(capi.ObjectCache.ContainsKey(EasyPlaceApiCacheKey) ? "available" : "not available")}.");
            return true;
        }

        private bool Fail(string reason)
        {
            IncompatibilityReason = reason;

            // Log each distinct reason once, not on every press or tick.
            if (reason != lastLoggedFailure)
            {
                lastLoggedFailure = reason;
                log.Warning($"Cannot read the Schematica Plus projection: {reason}.");
            }

            return false;
        }
    }
}
