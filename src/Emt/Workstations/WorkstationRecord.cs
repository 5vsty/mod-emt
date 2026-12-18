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

    /// <summary>Free text name next to the code; optional ('' when none).</summary>
    public string Name { get; set; } = string.Empty;

    public bool Active { get; set; } = true;

    /// <summary>null = not placed on the drawing.</summary>
    public WorkstationPosition? Position { get; set; }

    public string Description { get; set; } = string.Empty;

    /// <summary>Ids of the catalog error codes used at this workstation (no duplicates).</summary>
    public List<Guid> ErrorCodeIds { get; set; } = [];

    /// <summary>The user currently working at this workstation; null = nobody.</summary>
    public Guid? CurrentUserId { get; set; }

    /// <summary>
    /// A location of GroupManager (the list DeviceManager uses for Device.LocationId); null = none. Only the id is stored, the name is
    /// looked up when the workstation is read (FEATURE-2026-005).
    /// </summary>
    public Guid? LocationId { get; set; }

    /// <summary>
    /// FEATURE-2026-007: one of <see cref="WorkstationConstants.Types.ALL"/>, set when the workstation is created and never changed after
    /// (records written before have <see cref="WorkstationConstants.Types.DEFAULT"/>).
    /// </summary>
    public string Type { get; init; } = WorkstationConstants.Types.DEFAULT;

    /// <summary>
    /// FEATURE-2026-007: the template whose error codes the workstation uses; null = chosen by hand. While it is set,
    /// <see cref="ErrorCodeIds"/> is a copy of the codes of the template, kept equal whenever the template changes (05 ADR-03).
    /// </summary>
    public Guid? TemplateId { get; set; }

    public Guid CreatedBy { get; init; }
    public string CreatedByName { get; init; } = string.Empty;
    public long CreatedAt { get; init; }
    public Guid ChangedBy { get; set; }
    public string ChangedByName { get; set; } = string.Empty;
    public long ChangedAt { get; set; }

    public long Version { get; set; }

    /// <summary>
    /// FEATURE-2026-007 (05 ADR-03): the <see cref="Version"/> of the last change a user made to this workstation (create, update, account).
    /// A change written because the template changed raises <see cref="Version"/> but keeps this one, so a window opened before can still
    /// save. 0 = not known (records written before), then it is <see cref="Version"/>; use <see cref="GetEditVersion"/>.
    /// </summary>
    public long EditVersion { get; set; }

    /// <summary>What happened to the workstation, oldest first (at most <see cref="WorkstationConstants.History.MAX_ENTRIES"/>).</summary>
    public List<WorkstationHistoryEntry> History { get; set; } = [];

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
        Active = Active,
        Position = Position,
        Description = Description,
        ErrorCodeIds = [.. ErrorCodeIds],
        CurrentUserId = CurrentUserId,
        LocationId = LocationId,
        Type = Type,
        TemplateId = TemplateId,
        CreatedBy = CreatedBy,
        CreatedByName = CreatedByName,
        CreatedAt = CreatedAt,
        ChangedBy = ChangedBy,
        ChangedByName = ChangedByName,
        ChangedAt = ChangedAt,
        Version = Version,
        EditVersion = EditVersion,
        History = [.. History],
        CreateRequestId = CreateRequestId,
        LastRequestId = LastRequestId,
    };

    /// <summary><see cref="EditVersion"/>, or <see cref="Version"/> for a record that does not know it.</summary>
    public long GetEditVersion() => EditVersion > 0 ? EditVersion : Version;

    /// <summary>WorkstationSummary (07 §3.2): snapshot, push, marker.</summary>
    /// <param name="resolveLocationName">
    /// The current name of a location of GroupManager, null when unknown (FEATURE-2026-005). Without it, or for an id GroupManager does not
    /// know (any more), LocationName is ''; LocationId is always the stored id.
    /// </param>
    /// <param name="resolveTemplateName">
    /// FEATURE-2026-007: the current name of a template, null when unknown. Without it, or for a template that does not exist (any more),
    /// TemplateName is ''; TemplateId is always the stored id.
    /// </param>
    public JObject ToSummaryJson(WorkstationConfig config, Func<Guid, string?>? resolveLocationName = null, Func<Guid, string?>? resolveTemplateName = null) => new()
    {
        ["Id"] = Id.ToString(),
        [WorkstationConstants.Fields.CODE] = Code,
        // the Name column of the Workstations table
        [WorkstationConstants.Fields.NAME] = Name,
        [WorkstationConstants.Fields.ACTIVE] = Active,
        [WorkstationConstants.Fields.POSITION] = Position?.ToJson() ?? (JToken)JValue.CreateNull(),
        // lets the error code window list the workstations that use a code without loading every workstation
        [WorkstationConstants.Fields.ERROR_CODE_IDS] = new JArray(ErrorCodeIds.Select(id => id.ToString())),
        [WorkstationConstants.Fields.LOCATION_ID] = LocationId is Guid locationId ? new JValue(locationId.ToString()) : JValue.CreateNull(),
        [WorkstationConstants.Fields.LOCATION_NAME] = LocationId is Guid location ? resolveLocationName?.Invoke(location) ?? string.Empty : string.Empty,
        // FEATURE-2026-007 (07 §1)
        [WorkstationConstants.Fields.TYPE] = Type,
        [WorkstationConstants.Fields.TEMPLATE_ID] = TemplateId is Guid templateId ? new JValue(templateId.ToString()) : JValue.CreateNull(),
        [WorkstationConstants.Fields.TEMPLATE_NAME] = TemplateId is Guid template ? resolveTemplateName?.Invoke(template) ?? string.Empty : string.Empty,
        ["Version"] = Version,
    };

    /// <summary>WorkstationDetail (07 §3.2): the summary plus the details, the error codes, the current user and the audit.</summary>
    /// <param name="resolveName">
    /// The current display name of a user, null when unknown. The names are looked up when the detail is read, so a renamed user and
    /// records written while UserManager could not tell the name show the right name; the stored name is only the fallback.
    /// </param>
    /// <param name="resolveLocationName">As in <see cref="ToSummaryJson"/>.</param>
    /// <param name="resolveTemplateName">As in <see cref="ToSummaryJson"/>.</param>
    public JObject ToDetailJson(WorkstationConfig config, Func<Guid, string?>? resolveName = null, Func<Guid, string?>? resolveLocationName = null, Func<Guid, string?>? resolveTemplateName = null)
    {
        string NameOf(Guid userId, string storedName) =>
            resolveName?.Invoke(userId) is { Length: > 0 } name ? name : IsIdText(storedName, userId) ? string.Empty : storedName;

        var json = ToSummaryJson(config, resolveLocationName, resolveTemplateName);
        json[WorkstationConstants.Fields.DESCRIPTION] = Description;
        json[WorkstationConstants.Fields.ERROR_CODE_IDS] = new JArray(ErrorCodeIds.Select(id => id.ToString()));
        json[WorkstationConstants.Fields.CURRENT_USER_ID] = CurrentUserId is Guid currentUser ? new JValue(currentUser.ToString()) : JValue.CreateNull();
        json[WorkstationConstants.Fields.CURRENT_USER_NAME] = CurrentUserId is Guid current ? NameOf(current, string.Empty) : string.Empty;
        json["CreatedBy"] = CreatedBy.ToString();
        json["CreatedByName"] = NameOf(CreatedBy, CreatedByName);
        json["CreatedAt"] = CreatedAt;
        json["ChangedBy"] = ChangedBy.ToString();
        json["ChangedByName"] = NameOf(ChangedBy, ChangedByName);
        json["ChangedAt"] = ChangedAt;
        json[WorkstationConstants.Fields.HISTORY] = new JArray(GetShownHistory().Select(entry => WorkstationHistoryJson.ToJson(entry, NameOf(entry.UserId, entry.UserName))));
        return json;
    }

    /// <summary>
    /// The history newest first. A workstation saved before the history existed has none: its creation and, if it was changed since,
    /// its last change (without details) are shown instead.
    /// </summary>
    public List<WorkstationHistoryEntry> GetShownHistory()
    {
        if (History.Count > 0)
        {
            // stored in the order it happened; reversed rather than sorted, so entries of the same millisecond keep their order
            return Enumerable.Reverse(History).ToList();
        }

        var shown = new List<WorkstationHistoryEntry>();
        if (Version > 1)
        {
            shown.Add(WorkstationHistoryEntry.Event(ChangedAt, ChangedBy, ChangedByName, WorkstationConstants.History.EVENT_CHANGED));
        }

        shown.Add(WorkstationHistoryEntry.Event(CreatedAt, CreatedBy, CreatedByName, WorkstationConstants.History.EVENT_CREATED));
        return shown;
    }

    /// <summary>Older versions stored the user id as the name when UserManager did not know the user; that is no name.</summary>
    private static bool IsIdText(string storedName, Guid userId) => Guid.TryParse(storedName, out var stored) && stored == userId;
}
