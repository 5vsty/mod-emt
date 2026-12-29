using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Chat;

/// <summary>A prepared sentence that is sent with one tap. A sent message keeps its text, so changing the sentence never changes a conversation.</summary>
public sealed record QuickMessage(Guid Id, string Text)
{
    public JObject ToJson() => new()
    {
        ["Id"] = Id.ToString(),
        ["Text"] = Text,
    };

    public static bool TryParse(JToken token, out QuickMessage item)
    {
        item = null!;
        if (token is not JObject json
            || !Guid.TryParse(json["Id"]?.ToString(), out var id) || id == Guid.Empty
            || json["Text"]?.Type != JTokenType.String)
        {
            return false;
        }

        item = new QuickMessage(id, json["Text"]!.Value<string>()!);
        return true;
    }

    /// <summary>false when it is no array or one entry is broken: a list is never taken over in part.</summary>
    public static bool TryParseList(JToken? token, out List<QuickMessage> items)
    {
        items = [];
        if (token is not JArray array)
        {
            return false;
        }

        foreach (var entry in array)
        {
            if (!TryParse(entry, out var item))
            {
                return false;
            }

            items.Add(item);
        }

        return true;
    }
}

/// <summary>The whole list in its order; the version grows with every save.</summary>
public sealed record QuickMessageList(IReadOnlyList<QuickMessage> Items, long Version)
{
    public static readonly QuickMessageList Empty = new([], 0);
}
