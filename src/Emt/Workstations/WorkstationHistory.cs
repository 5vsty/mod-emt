using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>The two kinds of history entries, numbered as in DeviceManager (0 = field changes, 1 = event).</summary>
public enum WorkstationHistoryType
{
    Changes = 0,
    Event = 1,
}

/// <summary>One changed field: the values as shown at the time of the change ('' = empty).</summary>
public sealed record WorkstationHistoryChange(string FieldName, string OldValue, string NewValue);

/// <summary>
/// One entry of the history of a workstation (shown like the history of DeviceManager). <see cref="UserName"/> is the name at the time
/// of the change; the detail looks the name up again by <see cref="UserId"/> when it is read.
/// </summary>
public sealed record WorkstationHistoryEntry(long PerformedAt, Guid UserId, string UserName, WorkstationHistoryType Type, string? EventName, IReadOnlyList<WorkstationHistoryChange> Changes)
{
    public static WorkstationHistoryEntry Event(long at, Guid userId, string userName, string eventName) => new(at, userId, userName, WorkstationHistoryType.Event, eventName, []);

    public static WorkstationHistoryEntry FieldChanges(long at, Guid userId, string userName, IReadOnlyList<WorkstationHistoryChange> changes) => new(at, userId, userName, WorkstationHistoryType.Changes, null, changes);
}

/// <summary>The JSON of the history, the same keys on ILP and in the detail (the keys of DeviceManager's history).</summary>
public static class WorkstationHistoryJson
{
    public const string PERFORMED_DATE = "PerformedDate";
    public const string USER_ID = "UserId";
    public const string USER_NAME = "UserName";
    public const string TYPE = "Type";
    public const string EVENT_NAME = "EventName";
    public const string CHANGES = "Changes";
    public const string FIELD_NAME = "FieldName";
    public const string OLD_VALUE = "OldValue";
    public const string NEW_VALUE = "NewValue";

    /// <param name="userName">The name to write; null = the stored one.</param>
    public static JObject ToJson(WorkstationHistoryEntry entry, string? userName = null) => new()
    {
        [PERFORMED_DATE] = entry.PerformedAt,
        [USER_ID] = entry.UserId.ToString(),
        [USER_NAME] = userName ?? entry.UserName,
        [TYPE] = (int)entry.Type,
        [EVENT_NAME] = entry.EventName is null ? JValue.CreateNull() : entry.EventName,
        [CHANGES] = new JArray(entry.Changes.Select(change => new JObject
        {
            [FIELD_NAME] = change.FieldName,
            [OLD_VALUE] = change.OldValue,
            [NEW_VALUE] = change.NewValue,
        })),
    };

    public static string Serialize(IEnumerable<WorkstationHistoryEntry> entries) =>
        new JArray(entries.Select(entry => ToJson(entry))).ToString(Newtonsoft.Json.Formatting.None);

    /// <summary>The stored history; a broken entry is skipped, a broken text gives an empty history.</summary>
    public static List<WorkstationHistoryEntry> Parse(string? text)
    {
        var result = new List<WorkstationHistoryEntry>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        JArray array;
        try
        {
            array = JArray.Parse(text);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return result;
        }

        foreach (var item in array.OfType<JObject>())
        {
            if (item[PERFORMED_DATE]?.Type != JTokenType.Integer
                || !Guid.TryParse(item.Value<string>(USER_ID), out var userId)
                || item[TYPE]?.Type != JTokenType.Integer
                || !Enum.IsDefined(typeof(WorkstationHistoryType), item.Value<int>(TYPE)))
            {
                continue;
            }

            var changes = (item[CHANGES] as JArray ?? [])
                .OfType<JObject>()
                .Select(change => new WorkstationHistoryChange(change.Value<string>(FIELD_NAME) ?? string.Empty, change.Value<string>(OLD_VALUE) ?? string.Empty, change.Value<string>(NEW_VALUE) ?? string.Empty))
                .Where(change => change.FieldName.Length > 0)
                .ToList();

            result.Add(new WorkstationHistoryEntry(item.Value<long>(PERFORMED_DATE), userId, item.Value<string>(USER_NAME) ?? string.Empty, (WorkstationHistoryType)item.Value<int>(TYPE), item.Value<string>(EVENT_NAME), changes));
        }

        return result;
    }
}
