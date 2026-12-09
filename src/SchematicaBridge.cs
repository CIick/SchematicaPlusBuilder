using System.Collections;
using System.Reflection;
using Vintagestory.API.Client;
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
