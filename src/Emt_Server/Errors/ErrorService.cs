using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt_Server.Catalog;
using FSDEV.MOD.Emt.Emt_Server.Locations;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Errors;

public record SubmitResult(ErrorRecord Error, bool Duplicate, bool NoManagersConfigured);

/// <param name="CodeDescription">the description of the error code as it is now in the catalog (it explains the problem; a change in the catalog shows on every error of the code).</param>
public record ErrorDetailResult(ErrorRecord Error, List<ErrorAction> AllowedActions, string CodeDescription = "");

/// <param name="WorkstationScoped">true = the codes are the codes of the user's workstation (FEATURE-2026-003, FR-08).</param>
/// <param name="Workstation">The user's workstation (FEATURE-2026-006, FR-01); when set the form asks no location: LocationEnabled is false and Locations is empty.</param>
public record ReportFormData(List<ErrorCode> Codes, IReadOnlyList<LocationOption> Locations, bool NoActiveCodes, bool LocationEnabled = true, bool WorkstationScoped = false, ReportWorkstation? Workstation = null);

/// <summary>
/// The business logic of the errors. Every operation checks the permission of the calling user itself, the user always comes from
/// the session and never from the payload (BR-06). An error is only changed after the new state was written to ILP successfully.
/// </summary>
public class ErrorService : INotificationStateStore
{
    private const string LOG_PREFIX = $"[{nameof(ErrorService)}]";

    /// <summary>The name in the history and as "last changed by" when the ticketing module caused the change (nobody of EMT did).</summary>
    public const string TICKETING_ACTOR_NAME = "Ticketing";

    /// <summary>Not a failure: the ticket changes nothing on the error. Only used between <see cref="ApplyTicket"/> and <see cref="Change"/>.</summary>
    private const string NOTHING_TO_DO = "NothingToDo";

    private readonly IErrorStore Store;
    private readonly ErrorIndex Index;
    private readonly IErrorNumberSource Sequence;
    private readonly CatalogStore Catalog;
    private readonly LocationProvider Locations;
    private readonly EmtPermissionService Permissions;
    private readonly IClock Clock;
    private readonly List<IErrorObserver> Observers = [];

    private readonly object CreateLock = new();
    private readonly ConcurrentDictionary<Guid, object> ErrorLocks = new();

    private readonly bool LocationEnabled;

    /// <summary>Which codes a user may report (FEATURE-2026-003); null = every code, as before the workstations had codes.</summary>
    private IReportCodeScope? ReportScope;

    /// <param name="locationEnabled">false = the facility structure is never read and a report needs no location (config Location.Enabled).</param>
    public ErrorService(IErrorStore store, ErrorIndex index, IErrorNumberSource sequence, CatalogStore catalog, LocationProvider locations, EmtPermissionService permissions, IClock clock, bool locationEnabled = true)
    {
        LocationEnabled = locationEnabled;
        Store = store;
        Index = index;
        Sequence = sequence;
        Catalog = catalog;
        Locations = locations;
        Permissions = permissions;
        Clock = clock;
    }

    public void AddObserver(IErrorObserver observer) => Observers.Add(observer);

    /// <summary>
    /// Limits the report form and the report to the codes of the user's workstation (ADR-02). Set once during the start, before FES passes
    /// on any message; without it every code can be reported.
    /// </summary>
    public void UseReportCodeScope(IReportCodeScope scope) => ReportScope = scope;

    private ReportCodeScope GetReportScope(Guid userId) => ReportScope?.GetFor(userId) ?? ReportCodeScope.All;

    public bool TryGet(Guid errorId, [NotNullWhen(true)] out ErrorRecord? error)
    {
        if (Index.TryGet(errorId, out var current))
        {
            error = current.Clone();
            return true;
        }

        error = null;
        return false;
    }

    /// <summary>
    /// Remembers the notification of an error (FR-24). Written under the lock of the error like every change, but it is no change of the error:
    /// no version, no event, no message to the tables.
    /// </summary>
    public bool TrySetNotification(Guid errorId, string notificationId, string state)
    {
        lock (ErrorLocks.GetOrAdd(errorId, _ => new object()))
        {
            if (!Index.TryGet(errorId, out var current))
            {
                return false;
            }

            var updated = current.Clone();
            updated.NotificationId = notificationId;
            updated.NotificationState = state;
            if (!Store.TryUpdate(updated))
            {
                return false;
            }

            Index.Set(updated);
            return true;
        }
    }

    public OperationResult<ReportFormData> GetReportFormData(Guid userId)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<ReportFormData>.Fail(Reasons.FORBIDDEN);
        }

        var scope = GetReportScope(userId);
        if (scope.Kind == ReportScopeKind.Unavailable)
        {
            return OperationResult<ReportFormData>.Fail(Reasons.UNAVAILABLE);
        }

        // the workstation of the user replaces the location, so the structure is not read (FEATURE-2026-006, FR-02, OQ-01)
        var workstation = scope.Kind == ReportScopeKind.Assigned ? scope.Workstation : null;
        IReadOnlyList<LocationOption> locations = [];
        if (LocationEnabled && workstation is null && !Locations.TryGetAll(out locations!))
        {
            return OperationResult<ReportFormData>.Fail(Reasons.UNAVAILABLE);
        }

        var codes = Catalog.GetActiveForReport();
        var workstationScoped = scope.Kind == ReportScopeKind.Assigned;
        if (workstationScoped)
        {
            // the codes of the user's workstation that are active; "other" is never one of them (FR-06, BR-06, BR-07)
            codes = codes.Where(code => !code.IsOther && scope.CodeIds.Contains(code.Id)).ToList();
        }

        return OperationResult<ReportFormData>.Ok(new ReportFormData(codes, locations, codes.Count == 0, LocationEnabled && workstation is null, workstationScoped, workstation));
    }

    public OperationResult<SubmitResult> Submit(Guid userId, Guid clientRequestId, string? locationId, Guid errorCodeId, string? description)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<SubmitResult>.Fail(Reasons.FORBIDDEN);
        }

        if (clientRequestId == Guid.Empty)
        {
            return OperationResult<SubmitResult>.Invalid([new ValidationError("ClientRequestId", ValidationKeys.REQUIRED)]);
        }

        // a resent request returns the error that was already created (NFR-05)
        if (Index.TryGetByClientRequestId(clientRequestId, out var existing))
        {
            return existing.ReporterUserId == userId
                ? OperationResult<SubmitResult>.Ok(new SubmitResult(existing, true, !Permissions.HasAnyManager()))
                : OperationResult<SubmitResult>.Fail(Reasons.FORBIDDEN);
        }

        // the workstation is taken at the time of the report from the assignment of the user, never from the request (FEATURE-2026-006, FR-03, BR-05)
        var scope = GetReportScope(userId);
        var workstation = scope.Kind == ReportScopeKind.Assigned ? scope.Workstation : null;

        var codeFound = Catalog.TryGet(errorCodeId, out var code);
        var errors = ErrorReportValidator.Validate(locationId, errorCodeId, codeFound && code.IsOther, description, LocationEnabled && workstation is null);
        if (errorCodeId != Guid.Empty && !codeFound)
        {
            errors.Add(new ValidationError("ErrorCodeId", ValidationKeys.INVALID));
        }

        if (errors.Count > 0)
        {
            return OperationResult<SubmitResult>.Invalid(errors);
        }

        if (!code.Active)
        {
            return OperationResult<SubmitResult>.Fail(Reasons.ERROR_CODE_INACTIVE);
        }

        // checked again here, so a code that is not offered cannot be reported directly either (FR-09, NFR-01); the same codes as the form
        if (scope.Kind == ReportScopeKind.Unavailable)
        {
            return OperationResult<SubmitResult>.Fail(Reasons.UNAVAILABLE);
        }

        if (scope.Kind == ReportScopeKind.Assigned && (code.IsOther || !scope.CodeIds.Contains(code.Id)))
        {
            Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(Submit)}] Report of user {userId} rejected: error code {code.Code} is not assigned to the user's workstation");
            return OperationResult<SubmitResult>.Fail(Reasons.ERROR_CODE_NOT_ASSIGNED);
        }

        // without the location switch no structure is read, the error just has no location
        var location = new LocationOption(string.Empty, string.Empty, string.Empty);
        if (workstation is not null)
        {
            // the workstation replaces the location: no LocationId, the path is the place text of the workstation (BR-04); a LocationId of the request is ignored
            location = new LocationOption(string.Empty, workstation.PlaceText, string.Empty);
        }
        else if (LocationEnabled)
        {
            if (!Locations.TryGetAll(out _))
            {
                return OperationResult<SubmitResult>.Fail(Reasons.UNAVAILABLE);
            }

            if (!Locations.TryGet(locationId!, out location))
            {
                return OperationResult<SubmitResult>.Fail(Reasons.LOCATION_NOT_FOUND);
            }
        }

        var now = Clock.UtcNowMs;
        var reporterName = GetUserName(userId);

        ErrorRecord record;
        lock (CreateLock)
        {
            // checked again under the lock, so two parallel requests with the same id create one error only
            if (Index.TryGetByClientRequestId(clientRequestId, out existing))
            {
                return OperationResult<SubmitResult>.Ok(new SubmitResult(existing, true, !Permissions.HasAnyManager()));
            }

            if (!Sequence.TryReserve(out var number, out var errorNumber))
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} No number for a new error (the IdManager did not answer)");
                return OperationResult<SubmitResult>.Fail(Reasons.UNAVAILABLE);
            }

            record = new ErrorRecord
            {
                Id = Guid.NewGuid(),
                Number = number,
                ErrorNumber = errorNumber,
                ClientRequestId = clientRequestId,
                Status = ErrorStatus.New,
                Severity = code.DefaultSeverity,
                ErrorCodeId = code.Id,
                ErrorCode = code.Code,
                CodeTitle = code.Title,
                LocationId = location.LocationId,
                LocationPath = location.Path,
                WorkstationId = workstation?.Id,
                WorkstationCode = workstation?.Code ?? string.Empty,
                WorkstationName = workstation?.Name ?? string.Empty,
                Description = description?.Trim() ?? string.Empty,
                ReporterUserId = userId,
                ReporterName = reporterName,
                ReportedAt = now,
                LastChangedAt = now,
                LastChangedByName = reporterName,
                Version = 1,
            };
            record.AddEvent(ErrorEventTypes.CREATED, userId, reporterName, now);

            if (!Store.TryCreate(record, number))
            {
                return OperationResult<SubmitResult>.Fail(Reasons.UNAVAILABLE);
            }

            Sequence.Commit(number);
            Index.Set(record);
        }

        if (!Catalog.TryMarkUsed(code.Id, now))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Could not mark error code {code.Code} as used");
        }

        Notify(record, ErrorChangeType.Created);

        return OperationResult<SubmitResult>.Ok(new SubmitResult(record, false, !Permissions.HasAnyManager()));
    }

    public OperationResult<List<ErrorRecord>> GetMyErrors(Guid userId)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<List<ErrorRecord>>.Fail(Reasons.FORBIDDEN);
        }

        return OperationResult<List<ErrorRecord>>.Ok(Index.GetOfReporter(userId, Clock.UtcNowMs, Constants.Limits.MY_ERRORS_RECENT_DAYS, Constants.Limits.MAX_MY_ERRORS));
    }

    /// <summary>
    /// "Alle Meldungen quittieren": the errors of the reporter that are done (resolved, or closed, rejected, cancelled) disappear from the
    /// reporter's lists and tiles. Errors that are still being handled stay: the reporter cannot dismiss a problem nobody has fixed yet. Only the
    /// reporter's view changes: status, handling, version and history stay as they are, managers and technicians still see the errors, and nobody
    /// is notified. Returns how many errors were dismissed.
    /// </summary>
    public OperationResult<int> DismissMyErrors(Guid userId)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<int>.Fail(Reasons.FORBIDDEN);
        }

        var dismissed = 0;
        var failed = false;
        foreach (var shown in Index.GetOfReporter(userId, Clock.UtcNowMs, Constants.Limits.MY_ERRORS_RECENT_DAYS, Constants.Limits.MAX_MY_ERRORS).Where(e => IsDone(e.Status)))
        {
            lock (ErrorLocks.GetOrAdd(shown.Id, _ => new object()))
            {
                // read again under the lock: the error may have been deleted or dismissed meanwhile
                if (!Index.TryGet(shown.Id, out var current) || current.ReporterDismissedAt != 0 || !IsDone(current.Status))
                {
                    continue;
                }

                var updated = current.Clone();
                updated.ReporterDismissedAt = Clock.UtcNowMs;
                if (!Store.TryUpdate(updated))
                {
                    failed = true;
                    continue;
                }

                Index.Set(updated);
                Notify(updated, ErrorChangeType.ReporterDismissed);
                dismissed++;
            }
        }

        return failed ? OperationResult<int>.Fail(Reasons.UNAVAILABLE) : OperationResult<int>.Ok(dismissed);
    }

    /// <summary>Nothing left to do for the reporter: the error is resolved or in a final status.</summary>
    private static bool IsDone(ErrorStatus status) => status == ErrorStatus.Resolved || ErrorLifecycle.IsFinal(status);

    public OperationResult<ErrorDetailResult> GetDetail(Guid userId, Guid errorId)
    {
        var isManager = Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS);
        var isReportPermitted = Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS);
        if (!isManager && !isReportPermitted)
        {
            return OperationResult<ErrorDetailResult>.Fail(Reasons.FORBIDDEN);
        }

        if (!Index.TryGet(errorId, out var error))
        {
            return OperationResult<ErrorDetailResult>.Fail(Reasons.NOT_FOUND);
        }

        // a reporter without the manage permission only sees the own errors, read only
        var isReporter = error.ReporterUserId == userId;
        if (!isManager && !isReporter)
        {
            return OperationResult<ErrorDetailResult>.Fail(Reasons.FORBIDDEN);
        }

        var allowed = ErrorLifecycle.GetAllowedActions(error.Status, isManager, isReporter && isReportPermitted);
        var codeDescription = Catalog.TryGet(error.ErrorCodeId, out var code) ? code.Description : string.Empty;
        return OperationResult<ErrorDetailResult>.Ok(new ErrorDetailResult(error, allowed, codeDescription));
    }

    /// <summary>
    /// Cancels a report that nobody works on yet (status NEW), with a reason: the reporter cancels the own report, an error manager any report
    /// (the status buttons of the manager are gone until the ticketing link, cancelling stays).
    /// </summary>
    public OperationResult<ErrorRecord> Cancel(Guid userId, Guid errorId, int expectedVersion, string? text)
    {
        var isManager = Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS);
        if (!isManager && !Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        var textErrors = ValidateActionText(ErrorAction.Cancel, text);
        if (textErrors.Count > 0)
        {
            return OperationResult<ErrorRecord>.Invalid(textErrors);
        }

        return Change(userId, errorId, expectedVersion, (error, now) =>
        {
            if (!isManager && error.ReporterUserId != userId)
            {
                return Reasons.NOT_REPORTER;
            }

            return ApplyStatusAction(error, ErrorAction.Cancel, text, userId, now);
        }, true);
    }

    /// <summary>
    /// Removes the error with its history for good (ILP, index, tables); only error managers may do this. Unlike the retention job
    /// it does not wait for a final status.
    /// </summary>
    public OperationResult<bool> Delete(Guid userId, Guid errorId)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<bool>.Fail(Reasons.FORBIDDEN);
        }

        lock (ErrorLocks.GetOrAdd(errorId, _ => new object()))
        {
            if (!Index.TryGet(errorId, out var error))
            {
                return OperationResult<bool>.Fail(Reasons.NOT_FOUND);
            }

            if (!Store.TryDelete(error))
            {
                return OperationResult<bool>.Fail(Reasons.UNAVAILABLE);
            }

            _ = Index.Remove(errorId);
            Notify(error, ErrorChangeType.Deleted);
        }

        _ = ErrorLocks.TryRemove(errorId, out _);
        return OperationResult<bool>.Ok(true);
    }

    public OperationResult<ErrorRecord> ChangeStatus(Guid userId, Guid errorId, string? action, int expectedVersion, string? text)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        if (!ErrorEnumExtensions.TryParseAction(action, out var parsedAction))
        {
            return OperationResult<ErrorRecord>.Invalid([new ValidationError("Action", ValidationKeys.INVALID)]);
        }

        // cancelling is the action of the reporter and has its own message
        if (ErrorLifecycle.IsReporterAction(parsedAction))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.INVALID_TRANSITION);
        }

        var textErrors = ValidateActionText(parsedAction, text);
        if (textErrors.Count > 0)
        {
            return OperationResult<ErrorRecord>.Invalid(textErrors);
        }

        return Change(userId, errorId, expectedVersion, (error, now) => ApplyStatusAction(error, parsedAction, text, userId, now), true);
    }

    public OperationResult<ErrorRecord> Assign(Guid userId, Guid errorId, Guid? assigneeUserId, int expectedVersion)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        return Change(userId, errorId, expectedVersion, (error, now) =>
        {
            if (!ErrorLifecycle.CanAssign(error.Status))
            {
                return Reasons.FINAL_STATE;
            }

            var assigneeName = string.Empty;
            if (assigneeUserId is not null)
            {
                // the assignee must be able to work on errors (AC-38)
                if (!Permissions.HasPermission(assigneeUserId.Value, Constants.Permissions.MANAGE_ERRORS))
                {
                    return Reasons.INVALID_ASSIGNEE;
                }

                assigneeName = GetUserName(assigneeUserId.Value);
            }

            var userName = GetUserName(userId);
            error.AddEvent(ErrorEventTypes.ASSIGNED, userId, userName, now, fromValue: NameOrNone(error.AssigneeName), toValue: NameOrNone(assigneeName));
            error.AssigneeUserId = assigneeUserId;
            error.AssigneeName = assigneeName;
            return null;
        }, true);
    }

    /// <summary>
    /// The ticket of the error (ticketing module) changed: the error takes over the ticket number, the status of the ticket and its assignee, and its
    /// own status follows the ticket (<see cref="TicketStatusMapping"/>). No user does this, so there is no permission check; the change is written to the history
    /// with the actor "Ticketing". Returns false when the error is unknown, final, or already as the ticket says.
    /// </summary>
    public bool ApplyTicket(Guid errorId, TicketSnapshot ticket)
    {
        var result = Change(Guid.Empty, errorId, null, (error, now) => MergeTicket(error, ticket, now), true, TICKETING_ACTOR_NAME);
        if (!result.Successful && !string.Equals(result.Reason, NOTHING_TO_DO, StringComparison.Ordinal) && !string.Equals(result.Reason, Reasons.NOT_FOUND, StringComparison.Ordinal))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The ticket {ticket.TicketNumber} could not be applied to error {errorId}: {result.Reason}");
        }

        return result.Successful;
    }

    /// <summary>
    /// The ticket of the error is gone from the ticketing module (it deletes a ticket when it archives it): the history says so, the ticket status is "Archived" and
    /// the error is resolved. Checked again under the lock of the error. Returns false when the error is unknown, resolved, final or linked to another ticket.
    /// </summary>
    public bool ApplyTicketGone(Guid errorId, Guid ticketGuid, string ticketNumber)
    {
        var result = Change(Guid.Empty, errorId, null, (error, now) => MergeTicketGone(error, ticketGuid, ticketNumber, now), true, TICKETING_ACTOR_NAME);
        if (!result.Successful && !string.Equals(result.Reason, NOTHING_TO_DO, StringComparison.Ordinal) && !string.Equals(result.Reason, Reasons.NOT_FOUND, StringComparison.Ordinal))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The removal of the ticket {ticketNumber} could not be applied to error {errorId}: {result.Reason}");
        }

        return result.Successful;
    }

    private static string? MergeTicketGone(ErrorRecord error, Guid ticketGuid, string ticketNumber, long now)
    {
        if (error.TicketGuid != ticketGuid || string.Equals(error.TicketStatus, TicketStatuses.ARCHIVED, StringComparison.Ordinal) || ErrorLifecycle.IsFinal(error.Status))
        {
            return NOTHING_TO_DO;
        }

        // the status change comes last: the notification of a change follows the LAST event of the history
        error.AddEvent(ErrorEventTypes.TICKET_REMOVED, Guid.Empty, TICKETING_ACTOR_NAME, now, text: ticketNumber);
        var previousTicketStatus = error.TicketStatus;
        error.TicketStatus = TicketStatuses.ARCHIVED;

        // an error that is resolved already stays as it is, and so does one that a manager reopened after the ticket had said Done (the ticket said it before it vanished)
        var ticketWasDone = string.Equals(previousTicketStatus, TicketStatuses.DONE, StringComparison.Ordinal);
        if (error.Status == ErrorStatus.Resolved || ticketWasDone)
        {
            return null;
        }

        error.AddEvent(ErrorEventTypes.STATUS_CHANGED, Guid.Empty, TICKETING_ACTOR_NAME, now, "Ticket", error.Status.ToWire(), ErrorStatus.Resolved.ToWire(), ticketNumber);
        error.Status = ErrorStatus.Resolved;
        return null;
    }

    private string? MergeTicket(ErrorRecord error, TicketSnapshot ticket, long now)
    {
        if (ErrorLifecycle.IsFinal(error.Status))
        {
            return NOTHING_TO_DO;
        }

        // the ticket drives the status of the error only when the TICKET changes: a manager who reopens the error is not overruled by a ticket that stays as it is
        // (the assignee of the TICKET is compared with the one seen last time, not with the assignee of the error, which a manager may have set in EMT;
        // an error saved before that was recorded just takes the assignee of the ticket as seen, without a status change)
        var linkChanged = error.TicketGuid != ticket.TicketGuid;
        var assigneeSeen = error.TicketAssigneeKnown && !linkChanged;
        var ticketAssigneeChanged = !assigneeSeen || error.TicketAssigneeUserId != ticket.AssigneeUserId;
        var ticketChanged = linkChanged
            || !string.Equals(error.TicketStatus, ticket.Status, StringComparison.Ordinal)
            || (assigneeSeen && ticketAssigneeChanged);
        var changed = false;

        // the history first says that there is a ticket, then what it did: the notification of a change follows the LAST event of the history
        if (error.TicketGuid != ticket.TicketGuid)
        {
            error.AddEvent(ErrorEventTypes.TICKET_LINKED, Guid.Empty, TICKETING_ACTOR_NAME, now, text: ticket.TicketNumber);
            error.TicketGuid = ticket.TicketGuid;
            error.TicketNumber = ticket.TicketNumber;
            changed = true;
        }

        if (!string.Equals(error.TicketStatus, ticket.Status, StringComparison.Ordinal))
        {
            error.TicketStatus = ticket.Status;
            changed = true;
        }

        var target = ticketChanged ? TicketStatusMapping.GetTarget(error.Status, ticket.Status, ticket.AssigneeUserId is not null) : null;
        if (target is not null)
        {
            error.AddEvent(ErrorEventTypes.STATUS_CHANGED, Guid.Empty, TICKETING_ACTOR_NAME, now, "Ticket", error.Status.ToWire(), target.Value.ToWire(), ticket.TicketNumber);
            error.Status = target.Value;
            changed = true;
        }

        // the assignment comes last: the new assignee is told "assigned to you", the reporter who the handler is
        if (ticketAssigneeChanged && error.AssigneeUserId != ticket.AssigneeUserId && (assigneeSeen || ticket.AssigneeUserId is not null))
        {
            var assigneeName = ticket.AssigneeUserId is Guid assignee ? GetUserName(assignee) : string.Empty;
            error.AddEvent(ErrorEventTypes.ASSIGNED, Guid.Empty, TICKETING_ACTOR_NAME, now, fromValue: NameOrNone(error.AssigneeName), toValue: NameOrNone(assigneeName));
            error.AssigneeUserId = ticket.AssigneeUserId;
            error.AssigneeName = assigneeName;
            changed = true;
        }

        if (!error.TicketAssigneeKnown || error.TicketAssigneeUserId != ticket.AssigneeUserId)
        {
            error.TicketAssigneeUserId = ticket.AssigneeUserId;
            error.TicketAssigneeKnown = true;
            changed = true;
        }

        return changed ? null : NOTHING_TO_DO;
    }

    public OperationResult<ErrorRecord> ChangeSeverity(Guid userId, Guid errorId, string? severity, int expectedVersion)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        if (!ErrorEnumExtensions.TryParseSeverity(severity, out var newSeverity))
        {
            return OperationResult<ErrorRecord>.Invalid([new ValidationError("Severity", ValidationKeys.INVALID)]);
        }

        return Change(userId, errorId, expectedVersion, (error, now) =>
        {
            if (!ErrorLifecycle.CanAddNoteOrChangeSeverity(error.Status))
            {
                return Reasons.FINAL_STATE;
            }

            error.AddEvent(ErrorEventTypes.SEVERITY_CHANGED, userId, GetUserName(userId), now, fromValue: error.Severity.ToWire(), toValue: newSeverity.ToWire());
            error.Severity = newSeverity;
            return null;
        }, true);
    }

    /// <summary>Adds a note. A note does not change the version of the error, so nobody gets a conflict because of a note.</summary>
    public OperationResult<ErrorRecord> AddNote(Guid userId, Guid errorId, string? text)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        var errors = ErrorReportValidator.ValidateText(text, true, Constants.Limits.MAX_NOTE_LENGTH);
        if (errors.Count > 0)
        {
            return OperationResult<ErrorRecord>.Invalid(errors);
        }

        return Change(userId, errorId, null, (error, now) =>
        {
            if (!ErrorLifecycle.CanAddNoteOrChangeSeverity(error.Status))
            {
                return Reasons.FINAL_STATE;
            }

            error.AddEvent(ErrorEventTypes.NOTE_ADDED, userId, GetUserName(userId), now, text: text!.Trim());
            return null;
        }, false);
    }

    public OperationResult<List<EmtUser>> GetAssignableUsers(Guid userId)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<List<EmtUser>>.Fail(Reasons.FORBIDDEN);
        }

        return OperationResult<List<EmtUser>>.Ok(Permissions.GetUsersWithPermissionDetails(Constants.Permissions.MANAGE_ERRORS));
    }

    /// <summary>The text is mandatory for resolve, reopen, reject and cancel (BR-12, BR-13); for every action it is limited in length.</summary>
    private static List<ValidationError> ValidateActionText(ErrorAction action, string? text) =>
        ErrorReportValidator.ValidateText(text, ErrorLifecycle.RequiresText(action), Constants.Limits.MAX_NOTE_LENGTH);

    private string? ApplyStatusAction(ErrorRecord error, ErrorAction action, string? text, Guid userId, long now)
    {
        if (!ErrorLifecycle.TryGetTarget(error.Status, action, out var target))
        {
            return Reasons.INVALID_TRANSITION;
        }

        error.AddEvent(ErrorEventTypes.STATUS_CHANGED, userId, GetUserName(userId), now, action.ToWire(), error.Status.ToWire(), target.ToWire(), string.IsNullOrWhiteSpace(text) ? null : text.Trim());
        error.Status = target;
        error.FinalizedAt = ErrorLifecycle.IsFinal(target) ? now : 0;
        return null;
    }

    /// <summary>
    /// The common path of every change of an existing error: lock the error, check the version, let <paramref name="mutate"/> change a copy
    /// (it returns a Reason to refuse), write the copy to ILP and only then replace the error in the index.
    /// </summary>
    private OperationResult<ErrorRecord> Change(Guid userId, Guid errorId, int? expectedVersion, Func<ErrorRecord, long, string?> mutate, bool incrementVersion, string? actorName = null)
    {
        lock (ErrorLocks.GetOrAdd(errorId, _ => new object()))
        {
            if (!Index.TryGet(errorId, out var current))
            {
                return OperationResult<ErrorRecord>.Fail(Reasons.NOT_FOUND);
            }

            if (expectedVersion is not null && expectedVersion != current.Version)
            {
                return OperationResult<ErrorRecord>.Conflicted(current.LastChangedByName, current);
            }

            var now = Clock.UtcNowMs;
            var updated = current.Clone();
            var refusal = mutate(updated, now);
            if (refusal is not null)
            {
                return OperationResult<ErrorRecord>.Fail(refusal);
            }

            // a change that adds no event to the history (only bookkeeping of the ticket) keeps the version, so nobody who has the error open gets a conflict, and is no news for the notifications
            var eventsAdded = updated.Events.Count > current.Events.Count;
            if (incrementVersion && eventsAdded)
            {
                updated.Version = current.Version + 1;
            }

            if (eventsAdded)
            {
                updated.LastChangedAt = now;
                updated.LastChangedByName = actorName ?? GetUserName(userId);
            }

            if (!Store.TryUpdate(updated))
            {
                return OperationResult<ErrorRecord>.Fail(Reasons.UNAVAILABLE);
            }

            Index.Set(updated);
            Notify(updated, eventsAdded ? ErrorChangeType.Updated : ErrorChangeType.Refreshed);
            return OperationResult<ErrorRecord>.Ok(updated);
        }
    }

    private string GetUserName(Guid userId) => Permissions.TryGetDisplayName(userId, out var name) ? name : userId.ToString();

    private static string NameOrNone(string name) => name.Length == 0 ? "-" : name;

    private void Notify(ErrorRecord error, ErrorChangeType changeType)
    {
        foreach (var observer in Observers)
        {
            try
            {
                observer.OnErrorChanged(error.Clone(), changeType);
            }
            catch (Exception exception)
            {
                // an observer (table, push) must never undo or fail a change that is already persisted
                Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Observer {observer.GetType().Name} failed for error {error.ErrorNumber}");
            }
        }
    }
}
