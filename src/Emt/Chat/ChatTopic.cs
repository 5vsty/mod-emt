using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Chat;

/// <summary>What a conversation is about. The core only reads these fields.</summary>
/// <param name="Reference">The number people know the topic by; the title of the conversation is "Reference · Title".</param>
/// <param name="Context">Where it happened (free text, may be empty).</param>
/// <param name="CreatedAt">Unix time in ms; it places a topic nobody has written about yet in the list, which shows it as its time.</param>
/// <param name="IsOpen">false = nobody can read or write the conversation any more, it is about to be deleted.</param>
public sealed record ChatTopic(Guid Id, string Type, string Title, string Reference, string Context, Guid OwnerUserId, string OwnerName, long CreatedAt, bool IsOpen)
{
    public JObject ToJson() => new()
    {
        [ChatConstants.Fields.TOPIC_ID] = Id.ToString(),
        ["Title"] = Title,
        ["Reference"] = Reference,
        ["Context"] = Context,
        ["OwnerName"] = OwnerName,
        ["CreatedAt"] = CreatedAt,
    };
}
