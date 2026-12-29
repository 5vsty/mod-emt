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
    public bool? Active { get; init; }
    public WorkstationPosition? Position { get; init; }
    public bool PositionSent { get; init; }
    public bool PositionInvalid { get; init; }
    public string? Description { get; init; }

    /// <summary>null = not sent; otherwise the complete new list (no duplicates).</summary>
    public List<Guid>? ErrorCodeIds { get; init; }

    /// <summary>CurrentUserId was sent; then <see cref="CurrentUserId"/> null (or "") removes the user.</summary>
    public bool CurrentUserSent { get; init; }
    public Guid? CurrentUserId { get; init; }

    /// <summary>
    /// LocationId was sent (FEATURE-2026-005); then <see cref="LocationId"/> null (or "") removes the location. Not sent on an update =
    /// the stored location is kept. The id is checked against GroupManager by the service, not here.
    /// </summary>
    public bool LocationSent { get; init; }
    public Guid? LocationId { get; init; }

    /// <summary>
    /// FEATURE-2026-007: Type was sent. On create a missing Type is <see cref="WorkstationConstants.Types.DEFAULT"/> (frontends before the
    /// type), a Type sent as null or '' is rejected. On update a Type that is sent has to be the type of the workstation.
    /// </summary>
    public bool TypeSent { get; init; }
    public string? Type { get; init; }

    /// <summary>
    /// FEATURE-2026-007: TemplateId was sent; then <see cref="TemplateId"/> null (or "") means "no template". Not sent on an update = the
    /// workstation keeps its template. The template is checked by the service.
    /// </summary>
    public bool TemplateSent { get; init; }
    public Guid? TemplateId { get; init; }
}

/// <summary>
/// Server side validation of a workstation (03 § Data constraints v0.4, 07 §3.3). Only the code is mandatory; the optional location of
/// GroupManager (FEATURE-2026-005) is checked by the service against GroupManager. The position is checked for types and ranges only,
/// never against the drawing or the structure.
/// </summary>
public static class WorkstationValidator
{
    /// <param name="input">The values the workstation will have (for an update: the request merged over the current values).</param>
    /// <param name="validateCode">true on create; on update the code cannot change and is checked by the service.</param>
    public static List<ValidationError> Validate(WorkstationInput input, bool validateCode)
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

        if (input.PositionInvalid || (input.Position is not null && !IsValidPosition(input.Position)))
        {
            errors.Add(new(Fields.POSITION, Keys.POSITION_INVALID));
        }

        AddIfTooLong(errors, input.Name, Limits.NAME_MAX_LENGTH, Fields.NAME, Keys.NAME_TOO_LONG);
        AddIfTooLong(errors, input.Description, Limits.DESCRIPTION_MAX_LENGTH, Fields.DESCRIPTION, Keys.DESCRIPTION_TOO_LONG);

        return errors;
    }

    /// <summary>
    /// FEATURE-2026-007 (07 §3 #1, #2): the type of a new workstation. Not sent = <see cref="WorkstationConstants.Types.DEFAULT"/>; sent as
    /// null, '' or blanks = <see cref="Keys.TYPE_REQUIRED"/>; not one of <see cref="WorkstationConstants.Types.ALL"/> = <see cref="Keys.TYPE_INVALID"/>.
    /// </summary>
    /// <param name="type">The type the new workstation gets; only meaningful when no error was returned.</param>
    /// <returns>The error, or null when the type is fine.</returns>
    public static ValidationError? ValidateCreateType(WorkstationInput input, out string type)
    {
        type = WorkstationConstants.Types.DEFAULT;
        if (!input.TypeSent)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(input.Type))
        {
            return new ValidationError(Fields.TYPE, Keys.TYPE_REQUIRED);
        }

        if (!WorkstationConstants.Types.IsKnown(input.Type))
        {
            return new ValidationError(Fields.TYPE, Keys.TYPE_INVALID);
        }

        type = input.Type;
        return null;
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
