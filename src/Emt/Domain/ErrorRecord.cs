using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt.Domain;

public static class ErrorEventTypes
{
    public const string CREATED = "Created";
    public const string STATUS_CHANGED = "StatusChanged";
    public const string ASSIGNED = "Assigned";
    public const string SEVERITY_CHANGED = "SeverityChanged";
    public const string NOTE_ADDED = "NoteAdded";
    /// <summary>A ticket of the ticketing module points to the error (the text is the ticket number).</summary>
    public const string TICKET_LINKED = "TicketLinked";
    /// <summary>The ticket of the error is gone from the ticketing module (archived or deleted; the text is the ticket number).</summary>
    public const string TICKET_REMOVED = "TicketRemoved";
}

/// <summary>
/// One entry of the history of an error. Entries are only ever appended (NFR-06).
/// </summary>
public class ErrorEvent
{
    /// <summary>The <see cref="Action"/> of a status change that the ticket of the error caused.</summary>
    public const string TICKET_ACTION = "Ticket";

    /// <summary>Sequence number inside the error (1, 2, 3, ...).</summary>
    public int Seq { get; set; }
    public string EventType { get; set; } = string.Empty;
    public long At { get; set; }
    public Guid UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string? Action { get; set; }
    public string? FromValue { get; set; }
    public string? ToValue { get; set; }
    public string? Text { get; set; }

    public JObject ToJson() => JObject.FromObject(this, JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
}

public class ErrorRecord
{
    public const string NOTIFICATION_NONE = "None";
    public const string NOTIFICATION_ACTIVE = "Active";
    public const string NOTIFICATION_ARCHIVED = "Archived";
    public const string NOTIFICATION_FAILED = "Failed";

    public Guid Id { get; set; }
    public long Number { get; set; }
    public string ErrorNumber { get; set; } = string.Empty;
    public Guid ClientRequestId { get; set; }
    public ErrorStatus Status { get; set; }
    public Severity Severity { get; set; }
    public Guid ErrorCodeId { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public string CodeTitle { get; set; } = string.Empty;
    public string LocationId { get; set; } = string.Empty;
    public string LocationPath { get; set; } = string.Empty;

    /// <summary>
    /// FEATURE-2026-006: the workstation of the reporter at the time of the report, a snapshot like <see cref="CodeTitle"/> (BR-03). Null and empty
    /// when the reporter had none and for errors saved before the field existed.
    /// </summary>
    public Guid? WorkstationId { get; set; }
    public string WorkstationCode { get; set; } = string.Empty;
    public string WorkstationName { get; set; } = string.Empty;

    /// <summary>"Code \u00b7 Name" (just the code when the name is empty), empty without workstation.</summary>
    public string GetWorkstationText() => WorkstationCode.Length == 0 ? string.Empty : WorkstationName.Length == 0 ? WorkstationCode : $"{WorkstationCode} \u00b7 {WorkstationName}";
    public string Description { get; set; } = string.Empty;
    public Guid ReporterUserId { get; set; }
    public string ReporterName { get; set; } = string.Empty;
    public Guid? AssigneeUserId { get; set; }
    public string AssigneeName { get; set; } = string.Empty;
    public long ReportedAt { get; set; }
    public long LastChangedAt { get; set; }
    public string LastChangedByName { get; set; } = string.Empty;

    /// <summary>0 as long as the error is not ended (resolved, cancelled, closed, rejected).</summary>
    public long FinalizedAt { get; set; }

    /// <summary>When the error ended: <see cref="FinalizedAt"/>, or for an error that was resolved before FEATURE-2026-007 (it has none) the time of its last change.</summary>
    public long GetEndedAt() => FinalizedAt > 0 ? FinalizedAt : LastChangedAt;

    /// <summary>
    /// 0 = the reporter sees the error in the own lists. Set when the reporter dismisses all own errors ("Alle Meldungen quittieren"): the error
    /// only disappears from the reporter's page, its status and its handling do not change and managers and technicians still see it.
    /// </summary>
    public long ReporterDismissedAt { get; set; }

    /// <summary>The notification of the error in the Notifications module (FR-24) and its state: None, Active, Archived or Failed.</summary>
    public string NotificationId { get; set; } = string.Empty;
    public string NotificationState { get; set; } = NOTIFICATION_NONE;

    /// <summary>The ticket of the ticketing module that handles the error: its id and number (the link). Empty as long as there is none. The status of the ticket is not stored, it is read from the ticketing module.</summary>
    public Guid? TicketGuid { get; set; }
    public string TicketNumber { get; set; } = string.Empty;

    public int Version { get; set; }
    public List<ErrorEvent> Events { get; set; } = [];

    /// <summary>The status of the ticket of the error, read through <paramref name="lookup"/> (ticket id → status as the ticketing module has it; empty when it is not known). Empty without a ticket.</summary>
    public string GetTicketStatus(Func<Guid, string>? lookup) => TicketGuid is Guid ticketGuid && lookup is not null ? lookup(ticketGuid) : string.Empty;

    public ErrorRecord Clone()
    {
        var clone = (ErrorRecord)MemberwiseClone();
        clone.Events = Events.Select(e => new ErrorEvent
        {
            Seq = e.Seq,
            EventType = e.EventType,
            At = e.At,
            UserId = e.UserId,
            UserName = e.UserName,
            Action = e.Action,
            FromValue = e.FromValue,
            ToValue = e.ToValue,
            Text = e.Text,
        }).ToList();
        return clone;
    }

    public void AddEvent(string eventType, Guid userId, string userName, long at, string? action = null, string? fromValue = null, string? toValue = null, string? text = null)
    {
        Events.Add(new ErrorEvent
        {
            Seq = Events.Count == 0 ? 1 : Events.Max(e => e.Seq) + 1,
            EventType = eventType,
            At = at,
            UserId = userId,
            UserName = userName,
            Action = action,
            FromValue = fromValue,
            ToValue = toValue,
            Text = text,
        });
    }

    /// <summary>
    /// The newest remark of the handling side that the reporter may read: a note, or the text of a status action (resolve, reject, ...).
    /// What the reporter wrote himself (the text of a cancel) is no remark. Empty if there is none.
    /// </summary>
    public string GetLatestNote() => Events
        .Where(e => !string.IsNullOrWhiteSpace(e.Text) && (e.EventType == ErrorEventTypes.NOTE_ADDED || (e.EventType == ErrorEventTypes.STATUS_CHANGED && e.Action != ErrorAction.Cancel.ToWire())))
        .OrderByDescending(e => e.Seq)
        .Select(e => e.Text!.Trim())
        .FirstOrDefault() ?? string.Empty;

    /// <summary>The ticket ended the error and nobody of EMT did: only such an error becomes active again when its ticket is opened again.</summary>
    public bool WasEndedByTicket() => ErrorLifecycle.IsEnded(Status) && Events.LastOrDefault(e => e.EventType == ErrorEventTypes.STATUS_CHANGED)?.Action == ErrorEvent.TICKET_ACTION;

    /// <summary>The last change made the error active again (its ticket was opened again).</summary>
    public bool WasJustReopened() => ErrorLifecycle.IsActive(Status) && Events.LastOrDefault() is { EventType: ErrorEventTypes.STATUS_CHANGED, Action: ErrorEvent.TICKET_ACTION };

    public static string SerializeEvents(IEnumerable<ErrorEvent> events) => new JArray(events.Select(e => e.ToJson())).ToString(Formatting.None);

    public static bool TryParseEvents(string json, [NotNullWhen(true)] out List<ErrorEvent>? events)
    {
        events = null;
        try
        {
            events = JArray.Parse(json).Select(token => token.ToObject<ErrorEvent>()).Where(e => e is not null).Select(e => e!).ToList();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The ErrorSummary of the contract (07 §2.2). The description is only part of the detail view. <paramref name="ticketStatus"/> is the status of the ticket as the
    /// ticketing module has it now (see <see cref="GetTicketStatus"/>); it also decides on the ButtonState.
    /// </summary>
    public JObject ToSummaryJson(bool includeDescription = false, string ticketStatus = "")
    {
        var json = new JObject
        {
            ["ErrorId"] = Id.ToString(),
            ["ErrorNumber"] = ErrorNumber,
            ["Number"] = Number,
            ["Status"] = Status.ToWire(),
            ["Severity"] = Severity.ToWire(),
            ["ErrorCodeId"] = ErrorCodeId.ToString(),
            ["ErrorCode"] = ErrorCode,
            ["CodeTitle"] = CodeTitle,
            ["LocationId"] = LocationId,
            ["LocationPath"] = LocationPath,
            ["WorkstationId"] = WorkstationId is null ? string.Empty : WorkstationId.ToString(),
            ["WorkstationCode"] = WorkstationCode,
            ["WorkstationName"] = WorkstationName,
            ["ReporterUserId"] = ReporterUserId.ToString(),
            ["ReporterName"] = ReporterName,
            ["AssigneeUserId"] = AssigneeUserId is null ? JValue.CreateNull() : AssigneeUserId.ToString(),
            ["AssigneeName"] = AssigneeName,
            ["ReportedAt"] = ReportedAt,
            ["LastChangedAt"] = LastChangedAt,
            ["LastChangedByName"] = LastChangedByName,
            ["FinalizedAt"] = FinalizedAt,
            ["TicketId"] = TicketGuid is null ? string.Empty : TicketGuid.ToString(),
            ["TicketNumber"] = TicketNumber,
            ["TicketStatus"] = ticketStatus,
            ["ButtonState"] = ErrorLifecycle.GetButtonState(Status, TicketGuid is not null, ticketStatus),
            ["Version"] = Version,
        };

        if (includeDescription)
        {
            json["Description"] = Description;
        }

        return json;
    }
}
