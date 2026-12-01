using FSDEV.Common.Logger;
using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Workstations;

public sealed record WorkstationType(string Id, IReadOnlyDictionary<string, string> Name, string Icon);

/// <summary>
/// The block "Workstation" of the EMT ModuleConfig (07 §7). It is parsed from the merged config so that ModuleConfig itself stays
/// untouched (05 ADR-007). A missing block or a block that is not an object means "disabled"; broken optional parts are ignored.
/// </summary>
public sealed class WorkstationConfig
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationConfig)}]";

    public static readonly WorkstationConfig Disabled = new(false, [], new Dictionary<string, string>(), new Dictionary<string, IReadOnlyDictionary<string, string>>());

    public bool Enabled { get; }
    public IReadOnlyList<WorkstationType> Types { get; }

    /// <summary>Display name of a hall of the drawing, e.g. "Halle102" → "Hall 2".</summary>
    public IReadOnlyDictionary<string, string> HallLabels { get; }

    /// <summary>Display name of a band of a hall, e.g. "Halle102" → "1" → "OG".</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> FloorLabels { get; }

    private WorkstationConfig(bool enabled, IReadOnlyList<WorkstationType> types, IReadOnlyDictionary<string, string> hallLabels, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> floorLabels)
    {
        Enabled = enabled;
        Types = types;
        HallLabels = hallLabels;
        FloorLabels = floorLabels;
    }

    public bool IsKnownType(string typeId) => Types.Any(type => type.Id == typeId);

    /// <summary>HallLabels[Hall] or the hall name of the drawing; empty without position (07 §3.5).</summary>
    public string GetHallLabel(WorkstationPosition? position)
    {
        if (position is null)
        {
            return string.Empty;
        }

        return HallLabels.TryGetValue(position.Hall, out var label) && label.Length > 0 ? label : position.Hall;
    }

    /// <summary>FloorLabels[Hall][Floor] or the FloorRange of the position; empty without position (07 §3.5).</summary>
    public string GetFloorLabel(WorkstationPosition? position)
    {
        if (position is null)
        {
            return string.Empty;
        }

        return FloorLabels.TryGetValue(position.Hall, out var floors)
            && floors.TryGetValue(position.Floor.ToString(System.Globalization.CultureInfo.InvariantCulture), out var label)
            && label.Length > 0
            ? label
            : position.FloorRange;
    }

    /// <summary>"HallLabel / FloorLabel", empty without position.</summary>
    public string GetHallFloorLabel(WorkstationPosition? position) =>
        position is null ? string.Empty : $"{GetHallLabel(position)} / {GetFloorLabel(position)}";

    /// <summary>Reads the block "Workstation" of the merged ModuleConfig. Never fails: whatever cannot be read is disabled or empty.</summary>
    public static WorkstationConfig TryParse(JObject? moduleConfig)
    {
        if (moduleConfig is null || !moduleConfig.TryGetValue(WorkstationConstants.Config.WORKSTATION, out var blockToken))
        {
            Logging.Log(LogLevel.Info, $"{LOG_PREFIX} No block '{WorkstationConstants.Config.WORKSTATION}' in the ModuleConfig, workstations are disabled");
            return Disabled;
        }

        if (blockToken is not JObject block)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} '{WorkstationConstants.Config.WORKSTATION}' is not an object, workstations are disabled");
            return Disabled;
        }

        var enabled = block.TryGetValue(WorkstationConstants.Config.ENABLED, out var enabledToken) && enabledToken.Type == JTokenType.Boolean && enabledToken.Value<bool>();

        return new WorkstationConfig(enabled, ReadTypes(block), ReadHallLabels(block), ReadFloorLabels(block));
    }

    private static List<WorkstationType> ReadTypes(JObject block)
    {
        var types = new List<WorkstationType>();
        if (!block.TryGetValue(WorkstationConstants.Config.TYPES, out var typesToken))
        {
            return types;
        }

        if (typesToken is not JArray array)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} '{WorkstationConstants.Config.TYPES}' is not an array, no workstation types");
            return types;
        }

        foreach (var entry in array)
        {
            if (entry is not JObject type
                || !type.TryGetValue(WorkstationConstants.Config.TYPE_ID, out var idToken) || idToken.Type != JTokenType.String
                || idToken.Value<string>() is not { Length: > 0 } id)
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Skipping a workstation type without a string '{WorkstationConstants.Config.TYPE_ID}'");
                continue;
            }

            if (types.Any(existing => existing.Id == id))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Skipping the duplicate workstation type '{id}'");
                continue;
            }

            var names = new Dictionary<string, string>();
            if (type.TryGetValue(WorkstationConstants.Config.TYPE_NAME, out var nameToken) && nameToken is JObject nameObject)
            {
                foreach (var (language, text) in nameObject)
                {
                    if (text?.Type == JTokenType.String)
                    {
                        names[language] = text.Value<string>() ?? string.Empty;
                    }
                }
            }

            var icon = type.TryGetValue(WorkstationConstants.Config.TYPE_ICON, out var iconToken) && iconToken.Type == JTokenType.String ? iconToken.Value<string>() ?? string.Empty : string.Empty;
            types.Add(new WorkstationType(id, names, icon));
        }

        return types;
    }

    private static Dictionary<string, string> ReadHallLabels(JObject block)
    {
        var labels = new Dictionary<string, string>();
        if (!block.TryGetValue(WorkstationConstants.Config.HALL_LABELS, out var token) || token is not JObject hallLabels)
        {
            return labels;
        }

        foreach (var (hall, label) in hallLabels)
        {
            if (label?.Type == JTokenType.String)
            {
                labels[hall] = label.Value<string>() ?? string.Empty;
            }
        }

        return labels;
    }

    private static Dictionary<string, IReadOnlyDictionary<string, string>> ReadFloorLabels(JObject block)
    {
        var labels = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (!block.TryGetValue(WorkstationConstants.Config.FLOOR_LABELS, out var token) || token is not JObject floorLabels)
        {
            return labels;
        }

        foreach (var (hall, floorsToken) in floorLabels)
        {
            if (floorsToken is not JObject floors)
            {
                continue;
            }

            var byFloor = new Dictionary<string, string>();
            foreach (var (floor, label) in floors)
            {
                if (label?.Type == JTokenType.String)
                {
                    byFloor[floor] = label.Value<string>() ?? string.Empty;
                }
            }

            labels[hall] = byFloor;
        }

        return labels;
    }
}
