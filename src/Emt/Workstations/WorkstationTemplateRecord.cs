using Newtonsoft.Json.Linq;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// FEATURE-2026-007 (05 ADR-02, 07 §5): a named set of error codes, stored on ILP at Emt/WorkstationTemplates/&lt;Id&gt;. A workstation of type
/// EMT can use one; its error codes are then the codes of the template. A template has no history of its own (Out of scope 9).
/// </summary>
public sealed class WorkstationTemplateRecord
{
    public Guid Id { get; init; }

    /// <summary>Trimmed, 1–<see cref="WorkstationConstants.TemplateLimits.NAME_MAX_LENGTH"/> characters.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><see cref="ToNameKey"/> of <see cref="Name"/>, unique per site.</summary>
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The error codes in the order they were saved (no duplicates).</summary>
    public List<Guid> ErrorCodeIds { get; set; } = [];

    public Guid CreatedBy { get; init; }
    public string CreatedByName { get; init; } = string.Empty;
    public long CreatedAt { get; init; }
    public Guid ChangedBy { get; set; }
    public string ChangedByName { get; set; } = string.Empty;
    public long ChangedAt { get; set; }
    public long Version { get; set; }

    /// <summary>Token of the create request, a resent create returns this template.</summary>
    public string CreateRequestId { get; init; } = string.Empty;

    /// <summary>The key that makes a name unique: trimmed and in upper case (like the code key of a workstation).</summary>
    public static string ToNameKey(string? name) => (name ?? string.Empty).Trim().ToUpperInvariant();

    public WorkstationTemplateRecord Clone() => new()
    {
        Id = Id,
        Name = Name,
        NameKey = NameKey,
        ErrorCodeIds = [.. ErrorCodeIds],
        CreatedBy = CreatedBy,
        CreatedByName = CreatedByName,
        CreatedAt = CreatedAt,
        ChangedBy = ChangedBy,
        ChangedByName = ChangedByName,
        ChangedAt = ChangedAt,
        Version = Version,
        CreateRequestId = CreateRequestId,
    };

    /// <summary>WorkstationTemplate (07 §1).</summary>
    /// <param name="workstationCount">The number of workstations using the template at this moment.</param>
    public JObject ToJson(int workstationCount) => new()
    {
        [Fields.TEMPLATE_ID] = Id.ToString(),
        [Fields.NAME] = Name,
        [Fields.ERROR_CODE_IDS] = new JArray(ErrorCodeIds.Select(id => id.ToString())),
        [Fields.WORKSTATION_COUNT] = workstationCount,
        [Fields.VERSION] = Version,
    };
}
