using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Chat;

/// <summary>The two sides of a conversation: the owner of the topic, and everybody who answers.</summary>
public enum ChatSide
{
    Owner,
    Agent,
}

/// <param name="Seq">1, 2, 3, ... inside the conversation, without gaps.</param>
/// <param name="Id">The id the client gave the message, so that a repeated send is not a second message.</param>
public sealed record ChatMessage(int Seq, Guid Id, Guid UserId, string UserName, ChatSide Side, long At, string Text)
{
    public JObject ToJson() => new()
    {
        ["Seq"] = Seq,
        ["Id"] = Id.ToString(),
        ["UserId"] = UserId.ToString(),
        ["UserName"] = UserName,
        ["Side"] = Side.ToString(),
        ["At"] = At,
        ["Text"] = Text,
    };

    public static bool TryParse(JToken token, out ChatMessage message)
    {
        message = null!;
        if (token is not JObject json
            || json["Seq"]?.Type != JTokenType.Integer
            || !Guid.TryParse(json["Id"]?.ToString(), out var id)
            || !Guid.TryParse(json["UserId"]?.ToString(), out var userId)
            || !Enum.TryParse<ChatSide>(json["Side"]?.ToString(), out var side) || !Enum.IsDefined(side)
            || json["At"]?.Type != JTokenType.Integer
            || json["Text"]?.Type != JTokenType.String)
        {
            return false;
        }

        message = new ChatMessage(json["Seq"]!.Value<int>(), id, userId, json["UserName"]?.ToString() ?? string.Empty, side, json["At"]!.Value<long>(), json["Text"]!.Value<string>()!);
        return true;
    }
}
