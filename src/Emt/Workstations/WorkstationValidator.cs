using FSDEV.MOD.Emt.Emt.Validation;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Limits = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Limits;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// The editable fields of a create or update request. null = the field was not sent.
/// <see cref="PositionInvalid"/> is set when Position was sent but is not a position object with the right types.
/// </summary>
public sealed record WorkstationInput
{
    public string? Code { get; init; }
    public string? Name { get; init; }
    public string? TypeId { get; init; }
    public string? Status { get; init; }
    public bool? Active { get; init; }
    public WorkstationPosition? Position { get; init; }
    public bool PositionSent { get; init; }
    public bool PositionInvalid { get; init; }
    public string? Description { get; init; }
    public string? Responsible { get; init; }
    public string? Notes { get; init; }
}

/// <summary>
/// Server side validation of a workstation (03 § Data constraints v0.4, 07 §3.3). Only code and name are mandatory, there is no
/// location field (AC-07, AC-64), the position is checked for types and ranges only, never against the drawing or the structure.
/// </summary>
public static class WorkstationValidator
{
    /// <param name="input">The values the workstation will have (for an update: the request merged over the current values).</param>
    /// <param name="validateCode">true on create; on update the code cannot change and is checked by the service.</param>
    /// <param name="unchangedTypeId">On update the current type: keeping it is allowed even if the site removed it from Workstation.Types.</param>
    public static List<ValidationError> Validate(WorkstationInput input, WorkstationConfig config, bool validateCode, string? unchangedTypeId = null)
    {
        var errors = new List<ValidationError>();

        if (validateCode)
        {
            if (string.IsNullOrWhiteSpace(input.Code))
            {
                errors.Add(new(Fields.CODE, Keys.CODE_REQUIRED));
            }
            else if (!CodeNormalizer.HasValidFormat(input.Code))
            {
                errors.Add(new(Fields.CODE, Keys.CODE_FORMAT));
            }
        }

        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            errors.Add(new(Fields.NAME, Keys.NAME_REQUIRED));
        }
        else if (name.Length > Limits.NAME_MAX_LENGTH)
        {
            errors.Add(new(Fields.NAME, Keys.NAME_TOO_LONG));
        }

        var typeId = input.TypeId ?? string.Empty;
        if (typeId.Length > 0 && typeId != unchangedTypeId && !config.IsKnownType(typeId))
        {
            errors.Add(new(Fields.TYPE_ID, Keys.TYPE_INVALID));
        }

        if (!WorkstationStatusExtensions.TryParse(input.Status, out _))
        {
            errors.Add(new(Fields.STATUS, Keys.STATUS_INVALID));
        }

        if (input.PositionInvalid || (input.Position is not null && !IsValidPosition(input.Position)))
        {
            errors.Add(new(Fields.POSITION, Keys.POSITION_INVALID));
        }

        AddIfTooLong(errors, input.Description, Limits.DESCRIPTION_MAX_LENGTH, Fields.DESCRIPTION, Keys.DESCRIPTION_TOO_LONG);
        AddIfTooLong(errors, input.Responsible, Limits.RESPONSIBLE_MAX_LENGTH, Fields.RESPONSIBLE, Keys.RESPONSIBLE_TOO_LONG);
        AddIfTooLong(errors, input.Notes, Limits.NOTES_MAX_LENGTH, Fields.NOTES, Keys.NOTES_TOO_LONG);

        return errors;
    }

    /// <summary>X, Y finite; Z whole in [-10000, 10000]; Hall 1–100; Floor in [0, 999]; FloorRange 1–30 characters.</summary>
    public static bool IsValidPosition(WorkstationPosition position) =>
        double.IsFinite(position.X)
        && double.IsFinite(position.Y)
        && position.Z >= Limits.Z_MIN && position.Z <= Limits.Z_MAX
        && !string.IsNullOrWhiteSpace(position.Hall) && position.Hall.Length <= Limits.HALL_MAX_LENGTH
        && position.Floor >= Limits.FLOOR_MIN && position.Floor <= Limits.FLOOR_MAX
        && !string.IsNullOrWhiteSpace(position.FloorRange) && position.FloorRange.Length <= Limits.FLOOR_RANGE_MAX_LENGTH;

    private static void AddIfTooLong(List<ValidationError> errors, string? text, int maxLength, string field, string key)
    {
        if (text is not null && text.Trim().Length > maxLength)
        {
            errors.Add(new(field, key));
        }
    }
}
