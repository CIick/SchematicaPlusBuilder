using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// Entry point for Schematica Plus Builder, an addon for Schematica Plus. Autobuild and the layer panel are
    /// client-side; paste also needs the mod on the server (in singleplayer it always is).
    /// </summary>
    public sealed class BuilderModSystem : ModSystem
    {
        public const string AutoBuildHotkeyCode = "schematicaplusbuilder_autobuild";
        public const string LayerHudHotkeyCode = "schematicaplusbuilder_layerhud";
        public const string PasteChannelName = "schematicaplusbuilder:paste";

        private ICoreClientAPI? capi;
        private IClientNetworkChannel? pasteChannel;
        private long tickListenerId = -1;
        private long hudTickListenerId = -1;

        public BuilderLog Log { get; private set; } = null!;

        public SchematicaBridge Bridge { get; private set; } = null!;

        public AutoBuilder AutoBuilder { get; private set; } = null!;

        public LayerMaterialsHud LayerHud { get; private set; } = null!;

        public override void Start(ICoreAPI api)
        {
            ArgumentNullException.ThrowIfNull(api);
            api.Network.RegisterChannel(PasteChannelName)
                .RegisterMessageType<PasteRequest>()
                .RegisterMessageType<UndoPasteRequest>();
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            ArgumentNullException.ThrowIfNull(api);
            var paster = new SchematicPasteServer(api);
            api.Network.GetChannel(PasteChannelName)
                .SetMessageHandler<PasteRequest>(paster.OnPasteRequest)
                .SetMessageHandler<UndoPasteRequest>(paster.OnUndoRequest);
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            ArgumentNullException.ThrowIfNull(api);
            capi = api;

            Log = new BuilderLog(api);
            Bridge = new SchematicaBridge(api, Log);
            AutoBuilder = new AutoBuilder(api, Bridge, Log);
            LayerHud = new LayerMaterialsHud(api, Bridge, Log);
            pasteChannel = api.Network.GetChannel(PasteChannelName);

            // Press to place once; hold to keep placing at the vanilla build rate.
            api.Input.RegisterHotKey(AutoBuildHotkeyCode, Lang.Get("schematicaplusbuilder:hotkey-autobuild"), GlKeys.R, HotkeyType.CharacterControls);
            api.Input.SetHotKeyHandler(AutoBuildHotkeyCode, _ =>
            {
                Log.Guard("autobuild hotkey", () => AutoBuilder.OnHotkeyPressed());
                return true;
            });
            tickListenerId = api.Event.RegisterGameTickListener(_ => Log.Guard("autobuild tick", () => AutoBuilder.OnTick(AutoBuildHotkeyCode)), 50);

            // Layer materials HUD: shown automatically in single-layer mode; Ctrl+L hides or shows it.
            api.Input.RegisterHotKey(LayerHudHotkeyCode, Lang.Get("schematicaplusbuilder:hotkey-layerhud"), GlKeys.L, HotkeyType.GUIOrOtherControls, ctrlPressed: true);
            api.Input.SetHotKeyHandler(LayerHudHotkeyCode, _ =>
            {
                Log.Guard("layer panel hotkey", ToggleLayerHud);
                return true;
            });
            hudTickListenerId = api.Event.RegisterGameTickListener(_ => Log.Guard("layer panel refresh", LayerHud.Refresh), 500);

            RegisterCommands(api);

            Log.Notification($"Loaded {Mod.Info.Version}. Hotkeys: autobuild '{DescribeHotkey(api, AutoBuildHotkeyCode)}', "
                + $"layer panel '{DescribeHotkey(api, LayerHudHotkeyCode)}'. Type .sbuilder for diagnostics.");
        }

        private void RegisterCommands(ICoreClientAPI api)
        {
            api.ChatCommands.Create("sbuilder")
                .WithDescription("Schematica Plus Builder diagnostics")
                .HandleWith(_ => TextCommandResult.Success(Status()))
                .BeginSubCommand("status")
                    .WithDescription("Show what autobuild and the layer panel see right now (also written to client-main.log)")
                    .HandleWith(_ => TextCommandResult.Success(Status()))
                .EndSubCommand()
                .BeginSubCommand("paste")
                    .WithDescription("Place the whole loaded schematic at its projected position instantly (needs the worldedit privilege). "
                        + "Clears the schematic's box first; add 'keep' to keep existing blocks where the schematic has air.")
                    .WithArgs(api.ChatCommands.Parsers.OptionalWord("keep"))
                    .HandleWith(args => Paste(args[0] as string))
                .EndSubCommand()
                .BeginSubCommand("undo")
                    .WithDescription("Revert the last paste")
                    .HandleWith(_ => UndoPaste())
                .EndSubCommand()
                .BeginSubCommand("debug")
                    .WithDescription("Toggle echoing the addon's debug log lines in chat")
                    .HandleWith(_ =>
                    {
                        Log.EchoToChat = !Log.EchoToChat;
                        Log.Notification("Chat echo of debug lines " + (Log.EchoToChat ? "on." : "off."));
                        return TextCommandResult.Success("Schematica Plus Builder debug echo " + (Log.EchoToChat ? "on" : "off") + ".");
                    })
                .EndSubCommand();
        }

        private TextCommandResult Paste(string? option)
        {
            bool keepExisting = string.Equals(option, "keep", StringComparison.OrdinalIgnoreCase);
            if (option != null && !keepExisting)
            {
                return TextCommandResult.Error("Usage: .sbuilder paste [keep]");
            }

            if (pasteChannel?.Connected != true)
            {
                return TextCommandResult.Error("Paste needs Schematica Plus Builder on the server too. In singleplayer it always is; on a server, ask the admin to install it.");
            }

            if (!Bridge.TryExportSchematic(out var schematic, out var origin, out string? error))
            {
                return TextCommandResult.Error("Paste: " + error);
            }

            var request = new PasteRequest
            {
                SchematicGzip = PasteRequest.Compress(schematic!.ToJson()),
                X = origin!.X,
                Y = origin.Y,
                Z = origin.Z,
                KeepExisting = keepExisting,
            };
            pasteChannel.SendPacket(request);
            Log.Notification($"Sent paste of {schematic.Indices.Count} blocks ({schematic.SizeX}x{schematic.SizeY}x{schematic.SizeZ}) at {origin}, "
                + $"{request.SchematicGzip.Length} bytes compressed, keep existing {keepExisting}.");
            return TextCommandResult.Success($"Pasting {schematic.Indices.Count} blocks...");
        }

        private TextCommandResult UndoPaste()
        {
            if (pasteChannel?.Connected != true)
            {
                return TextCommandResult.Error("Undo needs Schematica Plus Builder on the server too.");
            }

            pasteChannel.SendPacket(new UndoPasteRequest());
            return TextCommandResult.Success();
        }

        private string Status()
        {
            var status = new StringBuilder();
            status.Append("Schematica Plus Builder ").Append(Mod.Info.Version).Append('\n');

            if (Bridge.TryGetLayerState(out bool singleLayer, out int layer, out int maxLayer))
            {
                status.Append("Schematica Plus: ").Append(singleLayer ? $"layer mode, layer {layer}/{maxLayer}" : "all layers").Append('\n');
            }
            else
            {
                status.Append("Schematica Plus: ").Append(Bridge.IncompatibilityReason ?? "no schematic loaded").Append('\n');
            }

            status.Append(AutoBuilder.Diagnose()).Append('\n');
            status.Append("Layer panel: ").Append(LayerHud.Enabled ? (LayerHud.IsOpened() ? "shown" : "enabled, hidden") : "turned off");
            status.Append("; debug echo ").Append(Log.EchoToChat ? "on" : "off").Append('.');

            string text = status.ToString();
            Log.Notification("Status: " + text.Replace('\n', ' '));
            return text;
        }

        private static string DescribeHotkey(ICoreClientAPI api, string code)
        {
            return api.Input.HotKeys.TryGetValue(code, out var hotkey) ? hotkey.CurrentMapping?.ToString() ?? "unbound" : "unregistered";
        }

        private void ToggleLayerHud()
        {
            LayerHud.Enabled = !LayerHud.Enabled;
            Log.Debug("Layer panel turned " + (LayerHud.Enabled ? "on." : "off."));
            if (LayerHud.Enabled)
            {
                LayerHud.Refresh();
            }
            else
            {
                LayerHud.Hide();
            }
        }

        public override void Dispose()
        {
            if (capi != null && tickListenerId >= 0)
            {
                capi.Event.UnregisterGameTickListener(tickListenerId);
                tickListenerId = -1;
            }

            if (capi != null && hudTickListenerId >= 0)
            {
                capi.Event.UnregisterGameTickListener(hudTickListenerId);
                hudTickListenerId = -1;
            }

            LayerHud?.Hide();
            LayerHud?.Dispose();

            base.Dispose();
        }
    }
}
