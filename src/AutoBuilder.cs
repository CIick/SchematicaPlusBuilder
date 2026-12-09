using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// Places the block in the player's active hotbar slot into the Schematica Plus projection. It picks the lowest
    /// missing schematic position, within reach, that needs the held block and has a neighbouring block to place
    /// against, so nothing is placed floating in the air.
    /// </summary>
    /// <remarks>
    /// Placement goes through the vanilla client path (<see cref="ClientMain.OnPlayerTryPlace"/>), the same one a
    /// right-click uses. The server checks it exactly as it checks a normal placement: reach, land claims,
    /// replaceability and the block's own placement rules.
    /// </remarks>
    public sealed class AutoBuilder
    {
        /// <summary>Same as the vanilla build repeat delay (SystemMouseInWorldInteractions.BuildRepeatDelay).</summary>
        public const int RepeatDelayMs = 250;

        /// <summary>How many candidate positions to try per press before giving up.</summary>
        private const int MaxCandidatesPerAttempt = 24;

        /// <summary>Safety margin so client-side reach is never wider than the server's.</summary>
        private const double ReachMargin = 0.5;

        /// <summary>Directions to look for a support block, in order: below first, then the sides, then above.</summary>
        private static readonly BlockFacing[] SupportSearchOrder =
        {
            BlockFacing.DOWN, BlockFacing.NORTH, BlockFacing.EAST, BlockFacing.SOUTH, BlockFacing.WEST, BlockFacing.UP
        };

        private readonly ICoreClientAPI capi;
        private readonly SchematicaBridge bridge;
        private readonly BuilderLog log;
        private string? lastLoggedOutcome;
        // Null until the first attempt. (A long.MinValue sentinel would overflow in "now - last" and block every press.)
        private long? lastAttemptMs;

        public AutoBuilder(ICoreClientAPI capi, SchematicaBridge bridge, BuilderLog log)
        {
            this.capi = capi ?? throw new ArgumentNullException(nameof(capi));
            this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>Hotkey press. Attempts once, ignoring OS key-repeat events that arrive faster than the build rate.</summary>
        public bool OnHotkeyPressed()
        {
            if (!IsRateLimited())
            {
                TryPlace(reportFailures: true);
            }

            return true;
        }

        /// <summary>Called on the game tick. Keeps placing at the vanilla build rate while the hotkey is held.</summary>
        public void OnTick(string hotkeyCode)
        {
            if (!capi.Input.MouseGrabbed
                || !capi.Input.IsHotKeyPressed(hotkeyCode)
                || IsRateLimited())
            {
                return;
            }

            // Stay quiet on repeats so holding the key does not spam errors once the reachable work runs out.
            TryPlace(reportFailures: false);
        }

        /// <summary>True when the last attempt was less than <see cref="RepeatDelayMs"/> ago.</summary>
        private bool IsRateLimited()
        {
            return lastAttemptMs.HasValue && capi.ElapsedMilliseconds - lastAttemptMs.Value < RepeatDelayMs;
        }

        /// <summary>Tries to place the held block at the best schematic position. Returns true if one was placed.</summary>
        public bool TryPlace(bool reportFailures)
        {
            lastAttemptMs = capi.ElapsedMilliseconds;

            var player = capi.World.Player;
            var entity = player?.Entity;
            if (player == null || entity == null || player.WorldData.CurrentGameMode == EnumGameMode.Spectator)
            {
                return false;
            }

            if (!bridge.TryGetProjection(out var projection))
            {
                Report(reportFailures, "schematicaplusbuilder-incompatible", Lang.Get("schematicaplusbuilder:no-schematica"));
                return false;
            }

            if (projection.Count == 0)
            {
                Report(reportFailures, "schematicaplusbuilder-noschematic", Lang.Get("schematicaplusbuilder:no-schematic"));
                return false;
            }

            var heldStack = player.InventoryManager.ActiveHotbarSlot?.Itemstack;
            var heldBlock = heldStack?.Class == EnumItemClass.Block ? heldStack.Block : null;
            if (heldStack == null || heldBlock == null || heldBlock.Id == 0)
            {
                Report(reportFailures, "schematicaplusbuilder-noblock", Lang.Get("schematicaplusbuilder:no-block"));
                return false;
            }

            string heldName = heldBlock.GetHeldItemName(heldStack);
            var candidates = FindCandidates(entity, player.WorldData.PickingRange, projection, heldBlock);
            if (reportFailures)
            {
                log.Debug($"Autobuild pressed: holding {heldBlock.Code} (material {BlockMaterial.KeyOf(heldBlock)}), reach {player.WorldData.PickingRange:0.#}, "
                    + $"{projection.Count} projected blocks, {candidates.Count} candidate spot(s)"
                    + (candidates.Count > 0 ? $", lowest at {candidates[0].Position}." : "."));
            }

            if (candidates.Count == 0)
            {
                Report(reportFailures, "schematicaplusbuilder-notarget", Lang.Get("schematicaplusbuilder:no-target", heldName));
                return false;
            }

            string? firstFailure = null;
            int attempts = Math.Min(candidates.Count, MaxCandidatesPerAttempt);
            for (int i = 0; i < attempts; i++)
            {
                if (TryPlaceAt(entity, candidates[i].Position, heldBlock, heldStack, reportFailures, ref firstFailure))
                {
                    bridge.NotifyPlaced(candidates[i].Position);
                    lastLoggedOutcome = null;
                    return true;
                }
            }

            string reason = string.IsNullOrEmpty(firstFailure)
                ? Lang.Get("schematicaplusbuilder:reason-unknown")
                : Lang.Get("placefailure-" + firstFailure);
            Report(reportFailures, "schematicaplusbuilder-failed", Lang.Get("schematicaplusbuilder:failed", heldName, reason));
            return false;
        }

        /// <summary>One-line summary of what autobuild would do right now, without placing anything. Used by ".sbuilder status".</summary>
        public string Diagnose()
        {
            var player = capi.World.Player;
            var entity = player?.Entity;
            if (player == null || entity == null)
            {
                return "Autobuild: no player yet.";
            }

            if (!bridge.TryGetProjection(out var projection))
            {
                return "Autobuild: cannot read Schematica Plus (" + (bridge.IncompatibilityReason ?? "unknown reason") + ").";
            }

            var heldStack = player.InventoryManager.ActiveHotbarSlot?.Itemstack;
            var heldBlock = heldStack?.Class == EnumItemClass.Block ? heldStack.Block : null;
            if (heldBlock == null || heldBlock.Id == 0)
            {
                return $"Autobuild: {projection.Count} projected blocks; not holding a placeable block.";
            }

            var candidates = FindCandidates(entity, player.WorldData.PickingRange, projection, heldBlock);
            return $"Autobuild: {projection.Count} projected blocks; holding {heldBlock.Code} (material {BlockMaterial.KeyOf(heldBlock)}); "
                + $"reach {player.WorldData.PickingRange:0.#}; {candidates.Count} spot(s) ready"
                + (candidates.Count > 0 ? $", next would be {candidates[0].Position}." : ".");
        }

        private List<Candidate> FindCandidates(EntityPlayer entity, float pickingRange, IReadOnlyList<ProjectedBlock> projection, Block heldBlock)
        {
#pragma warning disable CS0618 // Avoid binding to the pre-1.22 Entity.Pos field, as Schematica Plus does.
            var entityPos = entity.SidedPos;
#pragma warning restore CS0618
            double eyeX = entityPos.X + entity.LocalEyePos.X;
            double eyeY = entityPos.Y + entity.LocalEyePos.Y;
            double eyeZ = entityPos.Z + entity.LocalEyePos.Z;

            double reach = Math.Max(1.0, pickingRange - ReachMargin);
            double reachSq = reach * reach;

            var accessor = capi.World.BlockAccessor;
            var matchByCode = new Dictionary<string, bool>(StringComparer.Ordinal);
            string heldKey = BlockMaterial.KeyOf(heldBlock);
            var candidates = new List<Candidate>();

            foreach (var target in projection)
            {
                double dx = target.X + 0.5 - eyeX;
                double dy = target.Y + 0.5 - eyeY;
                double dz = target.Z + 0.5 - eyeZ;
                double distSq = dx * dx + dy * dy + dz * dz;
                if (distSq > reachSq)
                {
                    continue;
                }

                if (!matchByCode.TryGetValue(target.BlockCode, out bool matches))
                {
                    matches = IsSameMaterial(heldBlock, heldKey, target);
                    matchByCode[target.BlockCode] = matches;
                }

                if (!matches)
                {
                    continue;
                }

                var pos = new BlockPos(target.X, target.Y, target.Z);
                var existing = accessor.GetBlock(pos);

                // Already built correctly.
                if (existing?.Code != null && string.Equals(existing.Code.ToString(), target.BlockCode, StringComparison.Ordinal))
                {
                    continue;
                }

                // Only fill empty or replaceable spots (air, water, tall grass...). A wrong solid block has to be broken first.
                if (existing != null && existing.Id != 0 && !existing.IsReplacableBy(heldBlock))
                {
                    continue;
                }

                if (!HasSupport(accessor, pos, heldBlock))
                {
                    continue;
                }

                candidates.Add(new Candidate(pos, distSq));
            }

            // Lowest first, so a structure is filled from the ground up; nearest first within a level.
            candidates.Sort(static (a, b) =>
            {
                int byY = a.Position.Y.CompareTo(b.Position.Y);
                return byY != 0 ? byY : a.DistanceSq.CompareTo(b.DistanceSq);
            });

            return candidates;
        }

        private bool TryPlaceAt(EntityPlayer entity, BlockPos target, Block heldBlock, ItemStack heldStack, bool verbose, ref string? firstFailure)
        {
            var accessor = capi.World.BlockAccessor;
            var game = (ClientMain)capi.World;

            foreach (var towardSupport in SupportSearchOrder)
            {
                if (!IsSupportBlock(accessor.GetBlock(target.AddCopy(towardSupport)), heldBlock))
                {
                    continue;
                }

                // Mimic a right-click on the support block's face that points at the target, after the vanilla offset step.
                var clickedFace = towardSupport.Opposite;
                var normal = clickedFace.Normali;
                var selection = new BlockSelection
                {
                    Position = target.Copy(),
                    Face = clickedFace,
                    HitPosition = new Vec3d(0.5 + 0.5 * normal.X, 0.5 + 0.5 * normal.Y, 0.5 + 0.5 * normal.Z),
                    DidOffset = true,
                    SelectionBoxIndex = 0
                };

                // OnPlayerTryPlace runs its access check and neighbour update against the player's current look
                // selection, not the one passed in, so point it at our selection for the duration of the call.
                var previousSelection = entity.BlockSelection;
                string? failureCode = null;
                bool placed;
                entity.BlockSelection = selection;
                try
                {
                    placed = game.OnPlayerTryPlace(selection, ref failureCode);
                }
                finally
                {
                    entity.BlockSelection = previousSelection;
                }

                if (placed)
                {
                    // Same feedback as a vanilla right-click build: place sound and arm swing.
                    var sounds = heldBlock.GetSounds(accessor, selection, heldStack);
                    if (sounds != null)
                    {
                        capi.World.PlaySoundAt(sounds.Place, target, 0.0);
                    }

                    game.HandSetAttackBuild = true;
                    log.Debug($"Placed {heldBlock.Code} at {target} against the block {towardSupport.Code} of it.");
                    return true;
                }

                firstFailure ??= failureCode;
                if (verbose)
                {
                    log.Debug($"  {target} against the block {towardSupport.Code} of it: refused ({failureCode ?? "no reason given"}).");
                }

                // These failures do not depend on which face was clicked; skip the other faces of this target.
                if (failureCode is "entityintersecting" or "claimed" or "outsideworld")
                {
                    return false;
                }
            }

            return false;
        }

        private static bool HasSupport(IBlockAccessor accessor, BlockPos pos, Block heldBlock)
        {
            foreach (var facing in SupportSearchOrder)
            {
                if (IsSupportBlock(accessor.GetBlock(pos.AddCopy(facing)), heldBlock))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>A block the player could click on to place against: not air, and not something placing would just replace.</summary>
        private static bool IsSupportBlock(Block? neighbour, Block heldBlock)
        {
            return neighbour != null && neighbour.Id != 0 && !neighbour.IsReplacableBy(heldBlock);
        }

        private bool IsSameMaterial(Block heldBlock, string heldKey, ProjectedBlock target)
        {
            if (BlockMaterial.IsChiseled(target))
            {
                return false;
            }

            var targetBlock = capi.World.GetBlock(new AssetLocation(target.BlockCode));
            if (targetBlock == null || targetBlock.Id == 0)
            {
                return false;
            }

            return targetBlock.Id == heldBlock.Id || string.Equals(BlockMaterial.KeyOf(targetBlock), heldKey, StringComparison.Ordinal);
        }

        private void Report(bool enabled, string errorCode, string message)
        {
            // Always log single presses; while the key is held, log only when the outcome changes, not every 250 ms.
            if (enabled || errorCode != lastLoggedOutcome)
            {
                lastLoggedOutcome = errorCode;
                log.Debug("Autobuild did not place: " + message);
            }

            if (enabled)
            {
                capi.TriggerIngameError(this, errorCode, message);
            }
        }

        private readonly record struct Candidate(BlockPos Position, double DistanceSq);
    }
}
