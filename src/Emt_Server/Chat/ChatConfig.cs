using FSDEV.MOD.Emt.Emt.Chat;
using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>The block "Chat" of the ModuleConfig. Missing or broken = disabled.</summary>
public static class ChatConfig
{
    public static bool IsEnabled(JObject? moduleConfig) =>
        moduleConfig?[ChatConstants.Config.CHAT] is JObject block
        && block[ChatConstants.Config.ENABLED] is { Type: JTokenType.Boolean } enabled
        && enabled.Value<bool>();
}
