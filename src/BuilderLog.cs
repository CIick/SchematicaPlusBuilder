using Vintagestory.API.Client;

namespace SchematicaPlusBuilder
{
    /// <summary>
    /// Logging for the addon. Everything is prefixed "[Schematica Plus Builder]". Notification lines go to
    /// client-main.log, Debug lines to client-debug.log. With <see cref="EchoToChat"/> on (".sbuilder debug"),
    /// debug lines are also shown in chat while testing.
    /// </summary>
    public sealed class BuilderLog
    {
        private const string Prefix = "[Schematica Plus Builder] ";

        private readonly ICoreClientAPI capi;

        public BuilderLog(ICoreClientAPI capi)
        {
            this.capi = capi ?? throw new ArgumentNullException(nameof(capi));
        }

        public bool EchoToChat { get; set; }

        public void Notification(string message)
        {
            capi.Logger.Notification(Prefix + message);
        }

        public void Warning(string message)
        {
            capi.Logger.Warning(Prefix + message);
            Echo("warning: " + message);
        }

        public void Debug(string message)
        {
            capi.Logger.Debug(Prefix + message);
            Echo(message);
        }

        public void Error(string context, Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            capi.Logger.Error(Prefix + context + ": " + exception);
            Echo("error in " + context + ": " + exception.Message);
        }

        /// <summary>Runs <paramref name="action"/> and logs any exception instead of letting it crash the game.</summary>
        public void Guard(string context, Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            try
            {
                action();
            }
#pragma warning disable CA1031 // A bug in a tick or hotkey handler must not take the game down.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Error(context, exception);
            }
        }

        private void Echo(string message)
        {
            if (EchoToChat)
            {
                capi.ShowChatMessage("[Builder] " + message);
            }
        }
    }
}
