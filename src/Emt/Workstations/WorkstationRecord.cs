using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// One workstation as stored on ILP at Emt/Workstations/&lt;Id&gt; (07 §6).
/// </summary>
public sealed class WorkstationRecord
{
    public Guid Id { get; init; }

    /// <summary>Trimmed, with the casing of the user; cannot change after the creation (BR-01).</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary><see cref="CodeNormalizer.ToKey"/> of <see cref="Code"/>, unique per site.</summary>
    public string CodeKey { get; init; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>"" = no type, otherwise one of Workstation.Types[].Id.</summary>
    public string TypeId { get; set; } = string.Empty;

    public WorkstationStatus Status { get; set; } = WorkstationStatus.Running;
    public bool Active { get; set; } = true;

    /// <summary>null = not placed on the drawing.</summary>
    public WorkstationPosition? Position { get; set; }

    public string Description { get; set; } = string.Empty;
    public string Responsible { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;

    public Guid CreatedBy { get; init; }
    public string CreatedByName { get; init; } = string.Empty;
    public long CreatedAt { get; init; }
    public Guid ChangedBy { get; set; }
    public string ChangedByName { get; set; } = string.Empty;
    public long ChangedAt { get; set; }

    public long Version { get; set; }

    /// <summary>Token of the create request, a resent create returns this workstation (NFR-07).</summary>
    public string CreateRequestId { get; init; } = string.Empty;

    /// <summary>Token of the last successful create or update, a resent update is not written twice (NFR-07).</summary>
    public string LastRequestId { get; set; } = string.Empty;

    public WorkstationRecord Clone() => new()
    {
        Id = Id,
        Code = Code,
        CodeKey = CodeKey,
        Name = Name,
        TypeId = TypeId,
        Status = Status,
        Active = Active,
        Position = Position,
        Description = Description,
        Responsible = Responsible,
        Notes = Notes,
        CreatedBy = CreatedBy,
        CreatedByName = CreatedByName,
        CreatedAt = CreatedAt,
        ChangedBy = ChangedBy,
        ChangedByName = ChangedByName,
        ChangedAt = ChangedAt,
        Version = Version,
        CreateRequestId = CreateRequestId,
        LastRequestId = LastRequestId,
    };

    /// <summary>WorkstationSummary (07 §3.2): snapshot, push, marker.</summary>
    public JObject ToSummaryJson(WorkstationConfig config) => new()
    {
        ["Id"] = Id.ToString(),
        [WorkstationConstants.Fields.CODE] = Code,
        [WorkstationConstants.Fields.NAME] = Name,
        [WorkstationConstants.Fields.TYPE_ID] = TypeId,
        [WorkstationConstants.Fields.STATUS] = Status.ToWire(),
        [WorkstationConstants.Fields.ACTIVE] = Active,
        [WorkstationConstants.Fields.POSITION] = Position?.ToJson() ?? (JToken)JValue.CreateNull(),
        ["HallLabel"] = config.GetHallLabel(Position),
        ["FloorLabel"] = config.GetFloorLabel(Position),
        ["Version"] = Version,
    };

    /// <summary>WorkstationDetail (07 §3.2): the summary plus the details and the audit.</summary>
    public JObject ToDetailJson(WorkstationConfig config)
    {
        var json = ToSummaryJson(config);
        json[WorkstationConstants.Fields.DESCRIPTION] = Description;
        json[WorkstationConstants.Fields.RESPONSIBLE] = Responsible;
        json[WorkstationConstants.Fields.NOTES] = Notes;
        json["CreatedBy"] = CreatedBy.ToString();
        json["CreatedByName"] = CreatedByName;
        json["CreatedAt"] = CreatedAt;
        json["ChangedBy"] = ChangedBy.ToString();
        json["ChangedByName"] = ChangedByName;
        json["ChangedAt"] = ChangedAt;
        return json;
    }
}
