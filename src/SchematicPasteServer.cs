using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// Server side of paste: places a schematic sent by a player, the same way WorldEdit's import tool does, and keeps
    /// one undo history per player. Only players with the "worldedit" privilege may paste; in singleplayer that is you.
    /// </summary>
    public sealed class SchematicPasteServer
    {
        /// <summary>Largest schematic JSON accepted, after decompression.</summary>
        private const int MaxJsonChars = 64 * 1024 * 1024;

        private readonly ICoreServerAPI sapi;
        private readonly Dictionary<string, IBlockAccessorRevertable> historyByPlayer = new();

        public SchematicPasteServer(ICoreServerAPI sapi)
        {
            this.sapi = sapi ?? throw new ArgumentNullException(nameof(sapi));
        }

        public void OnPasteRequest(IServerPlayer player, PasteRequest request)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(request);
            if (!CheckPrivilege(player))
            {
                return;
            }

            try
            {
                string json = PasteRequest.Decompress(request.SchematicGzip);
                if (json.Length > MaxJsonChars)
                {
                    Reply(player, "Paste refused: the schematic is too large.", EnumChatType.CommandError);
                    return;
                }

                string error = string.Empty;
                var schematic = BlockSchematic.LoadFromString(json, ref error);
                if (schematic == null)
                {
                    Reply(player, "Paste failed: " + error, EnumChatType.CommandError);
                    return;
                }

                var startPos = new BlockPos(request.X, request.Y, request.Z);
                var mode = request.KeepExisting ? EnumReplaceMode.ReplaceAllNoAir : EnumReplaceMode.ReplaceAll;
                var ba = GetHistory(player);

                schematic.Init(ba);
                int placed = schematic.Place(ba, sapi.World, startPos, mode, replaceMetaBlocks: true);
                schematic.PlaceDecors(ba, startPos);
                ba.Commit();
                schematic.PlaceEntitiesAndBlockEntities(ba, sapi.World, startPos, schematic.BlockCodes, schematic.ItemCodes);
                ba.CommitBlockEntityData();

                string message = $"Pasted {placed} blocks ({schematic.SizeX}x{schematic.SizeY}x{schematic.SizeZ}) at {request.X}, {request.Y}, {request.Z}"
                    + (request.KeepExisting ? ", keeping existing blocks where the schematic has air." : ".")
                    + " Type .sbuilder undo to revert.";
                sapi.Logger.Notification($"[Schematica Plus Builder] {player.PlayerName}: {message}");
                Reply(player, message, EnumChatType.CommandSuccess);
            }
#pragma warning disable CA1031 // A bad schematic must not take the server down; report it to the player instead.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                sapi.Logger.Error("[Schematica Plus Builder] Paste failed: " + exception);
                Reply(player, "Paste failed: " + exception.Message, EnumChatType.CommandError);
            }
        }

        public void OnUndoRequest(IServerPlayer player, UndoPasteRequest request)
        {
            ArgumentNullException.ThrowIfNull(player);
            ArgumentNullException.ThrowIfNull(request);
            if (!CheckPrivilege(player))
            {
                return;
            }

            if (!historyByPlayer.TryGetValue(player.PlayerUID, out var ba) || ba.CurrentHistoryState >= ba.AvailableHistoryStates)
            {
                Reply(player, "Nothing to undo.", EnumChatType.CommandError);
                return;
            }

            ba.ChangeHistoryState(1);
            Reply(player, "Undid the last paste.", EnumChatType.CommandSuccess);
        }

        private IBlockAccessorRevertable GetHistory(IServerPlayer player)
        {
            if (!historyByPlayer.TryGetValue(player.PlayerUID, out var ba))
            {
                ba = sapi.World.GetBlockAccessorRevertable(true, true);
                historyByPlayer[player.PlayerUID] = ba;
            }

            return ba;
        }

        private static bool CheckPrivilege(IServerPlayer player)
        {
            if (player.HasPrivilege("worldedit"))
            {
                return true;
            }

            Reply(player, "Paste needs the worldedit privilege.", EnumChatType.CommandError);
            return false;
        }

        private static void Reply(IServerPlayer player, string message, EnumChatType type)
        {
            player.SendMessage(GlobalConstants.GeneralChatGroup, "[Builder] " + message, type);
        }
    }
}
