using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// The point of a workstation on the drawing (07 §3.2): X, Y in the coordinate system of the dynamic objects, Z the lower bound of the
/// height band, Hall the hall name of the drawing, Floor the index of the band and FloorRange its display text. The placement step of the
/// Visualization computes Hall, Floor and FloorRange; the backend only checks types and ranges, never the geometry (05 ADR-004).
/// </summary>
public sealed record WorkstationPosition(double X, double Y, int Z, string Hall, int Floor, string FloorRange)
{
    public const string X_KEY = "X";
    public const string Y_KEY = "Y";
    public const string Z_KEY = "Z";
    public const string HALL_KEY = "Hall";
    public const string FLOOR_KEY = "Floor";
    public const string FLOOR_RANGE_KEY = "FloorRange";

    public JObject ToJson() => new()
    {
        [X_KEY] = X,
        [Y_KEY] = Y,
        [Z_KEY] = Z,
        [HALL_KEY] = Hall,
        [FLOOR_KEY] = Floor,
        [FLOOR_RANGE_KEY] = FloorRange,
    };

    /// <summary>
    /// Reads the Position of a payload. Absent or null is "no position" (true, null). An object with the right types gives the position,
    /// its ranges are checked by <see cref="WorkstationValidator"/>. Anything else is invalid (false).
    /// </summary>
    public static bool TryParse(JToken? token, out WorkstationPosition? position)
    {
        position = null;
        if (token is null || token.Type == JTokenType.Null)
        {
            return true;
        }

        if (token is not JObject json)
        {
            return false;
        }

        if (!TryGetNumber(json, X_KEY, out var x)
            || !TryGetNumber(json, Y_KEY, out var y)
            || !TryGetWholeNumber(json, Z_KEY, out var z)
            || !TryGetString(json, HALL_KEY, out var hall)
            || !TryGetWholeNumber(json, FLOOR_KEY, out var floor)
            || !TryGetString(json, FLOOR_RANGE_KEY, out var floorRange))
        {
            return false;
        }

        position = new WorkstationPosition(x, y, z, hall, floor, floorRange);
        return true;
    }

    private static bool TryGetNumber(JObject json, string key, out double value)
    {
        value = 0;
        if (!json.TryGetValue(key, out var token) || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
        {
            return false;
        }

        value = token.Value<double>();
        return true;
    }

    /// <summary>An integer that fits into an int; a float without fraction (e.g. 70.0 from JavaScript) is accepted too.</summary>
    private static bool TryGetWholeNumber(JObject json, string key, out int value)
    {
        value = 0;
        if (!TryGetNumber(json, key, out var number) || !double.IsFinite(number) || Math.Floor(number) != number || number < int.MinValue || number > int.MaxValue)
        {
            return false;
        }

        value = (int)number;
        return true;
    }

    private static bool TryGetString(JObject json, string key, out string value)
    {
        value = string.Empty;
        if (!json.TryGetValue(key, out var token) || token.Type != JTokenType.String)
        {
            return false;
        }

        value = token.Value<string>() ?? string.Empty;
        return true;
    }
}
