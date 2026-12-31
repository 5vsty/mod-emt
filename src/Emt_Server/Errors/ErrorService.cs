using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt_Server.Catalog;
using FSDEV.MOD.Emt.Emt_Server.Locations;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Errors;

public record SubmitResult(ErrorRecord Error, bool Duplicate, bool NoManagersConfigured);

/// <param name="Closed">the errors that were closed (cancelled) by "Acknowledge all".</param>
/// <param name="KeptWithTicket">the active errors that stay as they are because they have a ticket (the ticket is handled in the ticketing module).</param>
public record AcknowledgeAllResult(int Closed, int KeptWithTicket);

/// <param name="CodeDescription">the description of the error code as it is now in the catalog (it explains the problem; a change in the catalog shows on every error of the code).</param>
/// <param name="TicketStatus">the status of the ticket of the error as the ticketing module has it now; empty without a ticket or when it is not known.</param>
public record ErrorDetailResult(ErrorRecord Error, List<ErrorAction> AllowedActions, string CodeDescription = "", string TicketStatus = "", string TicketDescription = "", string TicketAssigneeName = "");

/// <param name="NoActiveCodes">true = there is no code but the "other" code (FEATURE-2026-007: that one is always offered).</param>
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

    /// <summary>Ticket id → status of the ticket as the ticketing module has it (the snapshot of the <see cref="Tickets.TicketWatcher"/>); null = no ticketing, the status is always empty.</summary>
    public Func<Guid, string>? TicketStatusOf { get; set; }

    /// <summary>Ticket id → text of the field "Description" of the ticket (<see cref="Tickets.TicketWatcher.GetDescription"/>); null = no ticketing, the text is always empty.</summary>
    public Func<Guid, string>? TicketDescriptionOf { get; set; }

    /// <summary>Ticket id → user the ticket is assigned to (<see cref="Tickets.TicketWatcher.GetAssignee"/>); null = no ticketing, there is never an assignee.</summary>
    public Func<Guid, Guid?>? TicketAssigneeOf { get; set; }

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

    public IReadOnlyList<Guid> GetActive() => Index.GetAll().Where(error => ErrorLifecycle.IsActive(error.Status)).Select(error => error.Id).ToList();

    public IReadOnlyList<Guid> GetEndedWithNotifications() =>
        Index.GetAll().Where(error => ErrorLifecycle.IsEnded(error.Status) && !string.IsNullOrWhiteSpace(error.NotificationId)).Select(error => error.Id).ToList();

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

        // FEATURE-2026-007 (OQ-A8, FR-A6): the operator page asks no location for any user (with or without a workstation), so the structure is never read here
        var workstation = scope.Kind == ReportScopeKind.Assigned ? scope.Workstation : null;
        IReadOnlyList<LocationOption> locations = [];

        // FEATURE-2026-007 (FR-A6, FR-A7, FR-A8): at most MAX_REPORT_CODES codes ordered by their code the way the page sorts them (numbers inside a code compare as numbers; the codes of the user's workstation when it has one, otherwise
        // all active codes), and the "other" code always as the last one: it does not depend on the workstation or on the switch of the settings
        var workstationScoped = scope.Kind == ReportScopeKind.Assigned;
        var regular = Catalog.GetActiveForReport().Where(code => !code.IsOther && (!workstationScoped || scope.CodeIds.Contains(code.Id)));
        var codes = regular.OrderBy(code => code.Code, NaturalStringComparer.Instance).Take(Constants.Limits.MAX_REPORT_CODES).ToList();
        var noRegularCodes = codes.Count == 0;
        codes.Add(GetOtherCode());

        // the "other" code is always there, so the form is never empty: NoActiveCodes only says that there is no other code than "other" (a user without codes still reports "other")
        return OperationResult<ReportFormData>.Ok(new ReportFormData(codes, locations, noRegularCodes, false, workstationScoped, workstation));
    }

    /// <summary>The "other" code of the catalog (it is always offered, see <see cref="GetReportFormData"/>); a catalog without it gets the standard one.</summary>
    private ErrorCode GetOtherCode() => Catalog.TryGet(Guid.Parse(Constants.Catalog.OTHER_CODE_ID), out var other) && other.IsOther ? other : CatalogStore.CreateOtherCode(Clock.UtcNowMs);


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
        var errors = ErrorReportValidator.Validate(locationId, errorCodeId, description, false);
        if (errorCodeId != Guid.Empty && !codeFound)
        {
            errors.Add(new ValidationError("ErrorCodeId", ValidationKeys.INVALID));
        }

        if (errors.Count > 0)
        {
            return OperationResult<SubmitResult>.Invalid(errors);
        }

        // the "other" code is always reported (also with the switch of the settings off); every other code has to be active
        if (!code.Active && !code.IsOther)
        {
            return OperationResult<SubmitResult>.Fail(Reasons.ERROR_CODE_INACTIVE);
        }

        // checked again here, so a code that is not offered cannot be reported directly either (FR-09, NFR-01); the same codes as the form
        if (scope.Kind == ReportScopeKind.Unavailable)
        {
            return OperationResult<SubmitResult>.Fail(Reasons.UNAVAILABLE);
        }

        if (scope.Kind == ReportScopeKind.Assigned && !code.IsOther && !scope.CodeIds.Contains(code.Id))
        {
            Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(Submit)}] Report of user {userId} rejected: error code {code.Code} is not assigned to the user's workstation");
            return OperationResult<SubmitResult>.Fail(Reasons.ERROR_CODE_NOT_ASSIGNED);
        }

        // FEATURE-2026-007 (OQ-A8, FR-A6): a report needs no location. A user without a workstation (scope All) sends none, so the error has no location; the structure is only read when
        // a LocationId is sent (Location.Enabled on), and a LocationId that is not valid or cannot be checked is ignored
        var location = new LocationOption(string.Empty, string.Empty, string.Empty);
        if (workstation is not null)
        {
            // the workstation replaces the location: no LocationId, the path is the place text of the workstation (BR-04); a LocationId of the request is ignored
            location = new LocationOption(string.Empty, workstation.PlaceText, string.Empty);
        }
        else if (LocationEnabled && !string.IsNullOrWhiteSpace(locationId) && Locations.TryGetAll(out _) && Locations.TryGet(locationId, out var sent))
        {
            location = sent;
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

    /// <summary>Nothing left to do for the reporter: the error is ended (resolved, cancelled, closed, rejected).</summary>
    private static bool IsDone(ErrorStatus status) => ErrorLifecycle.IsEnded(status);

    /// <summary>The status of the ticket of the error as the ticketing module has it now (<see cref="TicketStatusOf"/>); empty without ticket or when it is not known.</summary>
    public string GetTicketStatus(ErrorRecord error) => error.GetTicketStatus(TicketStatusOf);

    /// <summary>The ErrorSummary of the contract of an error, with the ticket status and the button state that are read from the ticketing module now.</summary>
    public JObject ToSummaryJson(ErrorRecord error, bool includeDescription = false) => error.ToSummaryJson(includeDescription, GetTicketStatus(error));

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

        var allowed = ErrorLifecycle.GetAllowedActions(error.Status, isManager, isReporter && isReportPermitted, error.TicketGuid is not null);
        var codeDescription = Catalog.TryGet(error.ErrorCodeId, out var code) ? code.Description : string.Empty;
        var ticketDescription = error.TicketGuid is Guid ticketGuid && TicketDescriptionOf is not null ? TicketDescriptionOf(ticketGuid) : string.Empty;
        return OperationResult<ErrorDetailResult>.Ok(new ErrorDetailResult(error, allowed, codeDescription, GetTicketStatus(error), ticketDescription, GetTicketAssigneeName(error)));
    }

    /// <summary>The name of the user the ticket of the error is assigned to; empty without ticket or assignee and for a user without a name (never an id: the reporter reads it).</summary>
    private string GetTicketAssigneeName(ErrorRecord error) =>
        error.TicketGuid is Guid ticketGuid && TicketAssigneeOf?.Invoke(ticketGuid) is Guid assignee && Permissions.TryGetDisplayName(assignee, out var name) ? name : string.Empty;

    /// <summary>
    /// Cancels the report of the reporter (FEATURE-2026-007, FR-B8): only the reporter of the error may do it, only while the error is active and has no ticket
    /// (the ticket is handled in the ticketing module, EMT does not change it). The reason is optional.
    /// </summary>
    public OperationResult<ErrorRecord> Cancel(Guid userId, Guid errorId, int expectedVersion, string? text)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS) && !Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        var textErrors = ValidateActionText(text);
        if (textErrors.Count > 0)
        {
            return OperationResult<ErrorRecord>.Invalid(textErrors);
        }

        // "has a ticket" is answered before the version is compared: the reporter whose page is out of date still learns that the error has a ticket now (the reply carries the error)
        if (Index.TryGet(errorId, out var known) && known.ReporterUserId == userId && ErrorLifecycle.IsActive(known.Status) && known.TicketGuid is not null)
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.HAS_TICKET, known);
        }

        return Change(userId, errorId, expectedVersion, (error, now) =>
        {
            if (error.ReporterUserId != userId)
            {
                return Reasons.NOT_REPORTER;
            }

            if (!ErrorLifecycle.TryGetTarget(error.Status, ErrorAction.Cancel, out _))
            {
                return Reasons.INVALID_TRANSITION;
            }

            return error.TicketGuid is not null ? Reasons.HAS_TICKET : ApplyStatusAction(error, ErrorAction.Cancel, text, userId, now);
        }, true);
    }

    /// <summary>The text of the history entry of an error that was closed by "Acknowledge all" (FEATURE-2026-008, 1.3).</summary>
    public const string ACKNOWLEDGE_ALL_TEXT = "Acknowledge all";

    /// <summary>
    /// "Acknowledge all" of the operator page (FEATURE-2026-008, 1.3, OQ-1…OQ-3): everything works again, nothing needs to be fixed. Every active error that the user
    /// reported at the workstation the user is at now and that has no ticket is cancelled, the same way as the reporter cancels one error (history, version, push, the notifications are archived because
    /// the error ended). An active error with a ticket stays as it is: EMT never closes a ticket, the technician finishes it. Errors of other users are not touched.
    /// Errors of another workstation are not touched either (FEATURE-2026-009, FR-04), nor are errors without a workstation while the user is at one: nothing proves where
    /// they were reported. A user at no workstation closes the own errors without a workstation.
    /// When writing one error fails, the others are still done and the result is Unavailable.
    /// </summary>
    /// <param name="expectedWorkstationId">The workstation the user confirmed on the page (Guid.Empty = the page showed none); when it is not the current one nothing is closed (Conflict).
    /// Null = a client that does not send it: the current workstation is used without the check.</param>
    public OperationResult<AcknowledgeAllResult> AcknowledgeAll(Guid userId, Guid? expectedWorkstationId = null)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.REPORT_ERRORS))
        {
            return OperationResult<AcknowledgeAllResult>.Fail(Reasons.FORBIDDEN);
        }

        // the workstation comes from the assignment of the user, as for a report; what the request says is only compared with it
        var scope = GetReportScope(userId);
        if (scope.Kind == ReportScopeKind.Unavailable)
        {
            return OperationResult<AcknowledgeAllResult>.Fail(Reasons.UNAVAILABLE);
        }

        var workstationId = scope.Kind == ReportScopeKind.Assigned ? scope.Workstation?.Id : null;
        if (expectedWorkstationId is { } expected && expected != (workstationId ?? Guid.Empty))
        {
            return OperationResult<AcknowledgeAllResult>.Fail(Reasons.CONFLICT);
        }

        var closed = 0;
        var kept = 0;
        var failed = false;
        foreach (var candidate in Index.GetAll().Where(e => e.ReporterUserId == userId && e.WorkstationId == workstationId && ErrorLifecycle.IsActive(e.Status)))
        {
            if (candidate.TicketGuid is not null)
            {
                kept++;
                continue;
            }

            // the error is read again under its lock: it may have got a ticket or ended meanwhile
            var result = Change(userId, candidate.Id, null, (error, now) =>
            {
                if (error.ReporterUserId != userId || error.WorkstationId != workstationId || !ErrorLifecycle.IsActive(error.Status))
                {
                    return NOTHING_TO_DO;
                }

                return error.TicketGuid is not null ? Reasons.HAS_TICKET : ApplyStatusAction(error, ErrorAction.Cancel, ACKNOWLEDGE_ALL_TEXT, userId, now);
            }, true);

            if (result.Successful)
            {
                closed++;
            }
            else if (string.Equals(result.Reason, Reasons.HAS_TICKET, StringComparison.Ordinal))
            {
                kept++;
            }
            else if (!string.Equals(result.Reason, NOTHING_TO_DO, StringComparison.Ordinal) && !string.Equals(result.Reason, Reasons.NOT_FOUND, StringComparison.Ordinal))
            {
                failed = true;
            }
        }

        return failed ? OperationResult<AcknowledgeAllResult>.Fail(Reasons.UNAVAILABLE) : OperationResult<AcknowledgeAllResult>.Ok(new AcknowledgeAllResult(closed, kept));
    }

    /// <summary>Resolves an active error (FEATURE-2026-007, FR-B4): the error manager closes an error without a ticket, or one whose problem is gone. The reason is optional.</summary>
    public OperationResult<ErrorRecord> Resolve(Guid userId, Guid errorId, int expectedVersion, string? text)
    {
        if (!Permissions.HasPermission(userId, Constants.Permissions.MANAGE_ERRORS))
        {
            return OperationResult<ErrorRecord>.Fail(Reasons.FORBIDDEN);
        }

        var textErrors = ValidateActionText(text);
        if (textErrors.Count > 0)
        {
            return OperationResult<ErrorRecord>.Invalid(textErrors);
        }

        return Change(userId, errorId, expectedVersion, (error, now) => ApplyStatusAction(error, ErrorAction.Resolve, text, userId, now), true);
    }

    /// <summary>
    /// The ticket of the error (ticketing module) was read: the error takes over the ticket (id and number) when it has none yet, is resolved when the ticket is
    /// done, cancelled when the ticket is rejected, and active again when the ticket is opened again (<see cref="MergeTicket"/>). Nothing else of the ticket is copied: its status is read from the ticketing module when it is needed. No user does this, so there is no
    /// permission check; the change is written to the history with the actor "Ticketing". Returns false when the error is unknown, ended, or already as the ticket says.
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
    /// The ticket of the error is gone from the ticketing module (it deletes a ticket when it archives it): the history says so and the error is resolved. Checked again under the
    /// lock of the error. Returns false when the error is unknown, ended or linked to another ticket.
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

    /// <summary>
    /// The status of a ticket of an error changed in the ticketing module (Open ↔ InProgress, or the ticket is gone): the pages of the reporter and the managers get the error again,
    /// so the button of the operator page and the ticket status of the detail follow. The error itself is not written (its version stays).
    /// </summary>
    public void RefreshTicket(Guid ticketGuid)
    {
        foreach (var error in Index.GetByTicket(ticketGuid).Where(e => ErrorLifecycle.IsActive(e.Status)))
        {
            Notify(error, ErrorChangeType.Refreshed);
        }
    }

    private static string? MergeTicketGone(ErrorRecord error, Guid ticketGuid, string ticketNumber, long now)
    {
        if (error.TicketGuid != ticketGuid || ErrorLifecycle.IsEnded(error.Status))
        {
            return NOTHING_TO_DO;
        }

        // the status change comes last: the notification of a change follows the LAST event of the history
        error.AddEvent(ErrorEventTypes.TICKET_REMOVED, Guid.Empty, TICKETING_ACTOR_NAME, now, text: ticketNumber);
        ChangeStatusByTicket(error, ErrorStatus.Resolved, now, ticketNumber);
        return null;
    }

    private string? MergeTicket(ErrorRecord error, TicketSnapshot ticket, long now)
    {
        if (ErrorLifecycle.IsEnded(error.Status))
        {
            return ReopenByTicket(error, ticket, now);
        }

        var changed = false;

        // the history first says that there is a ticket, then what it did
        if (error.TicketGuid != ticket.TicketGuid)
        {
            error.AddEvent(ErrorEventTypes.TICKET_LINKED, Guid.Empty, TICKETING_ACTOR_NAME, now, text: ticket.TicketNumber);
            error.TicketGuid = ticket.TicketGuid;
            error.TicketNumber = ticket.TicketNumber;
            changed = true;
        }

        if (string.Equals(ticket.Status, TicketStatuses.DONE, StringComparison.Ordinal))
        {
            if (string.Equals(ticket.Resolution, TicketResolutions.REJECTED, StringComparison.Ordinal))
            {
                ChangeStatusByTicket(error, ErrorStatus.Cancelled, now, ticket.Reason.Length == 0 ? ticket.TicketNumber : $"{ticket.TicketNumber}: {ticket.Reason}");
            }
            else
            {
                ChangeStatusByTicket(error, ErrorStatus.Resolved, now, ticket.TicketNumber);
            }

            changed = true;
        }

        return changed ? null : NOTHING_TO_DO;
    }

    /// <summary>
    /// FEATURE-2026-010 Q-06: the ticket that ended the error is worked on again, so the error is active again, unless it was reported again meanwhile. An error that a person ended stays ended.
    /// </summary>
    private string? ReopenByTicket(ErrorRecord error, TicketSnapshot ticket, long now)
    {
        if (error.TicketGuid != ticket.TicketGuid || ticket.Status is not (TicketStatuses.OPEN or TicketStatuses.IN_PROGRESS) || !error.WasEndedByTicket() || Index.WasReportedAgain(error))
        {
            return NOTHING_TO_DO;
        }

        ChangeStatusByTicket(error, ErrorStatus.New, now, ticket.TicketNumber);
        return null;
    }

    /// <summary>The ticket ends the error (it is done, rejected or gone) or makes it active again: the actor is the ticketing module.</summary>
    private static void ChangeStatusByTicket(ErrorRecord error, ErrorStatus status, long now, string text)
    {
        error.AddEvent(ErrorEventTypes.STATUS_CHANGED, Guid.Empty, TICKETING_ACTOR_NAME, now, ErrorEvent.TICKET_ACTION, error.Status.ToWire(), status.ToWire(), text);
        error.Status = status;
        error.FinalizedAt = ErrorLifecycle.IsEnded(status) ? now : 0;
    }

    /// <summary>The text of an action is optional; it is limited in length.</summary>
    private static List<ValidationError> ValidateActionText(string? text) =>
        ErrorReportValidator.ValidateText(text, false, Constants.Limits.MAX_NOTE_LENGTH);

    private string? ApplyStatusAction(ErrorRecord error, ErrorAction action, string? text, Guid userId, long now)
    {
        if (!ErrorLifecycle.TryGetTarget(error.Status, action, out var target))
        {
            return Reasons.INVALID_TRANSITION;
        }

        error.AddEvent(ErrorEventTypes.STATUS_CHANGED, userId, GetUserName(userId), now, action.ToWire(), error.Status.ToWire(), target.ToWire(), string.IsNullOrWhiteSpace(text) ? null : text.Trim());
        error.Status = target;
        error.FinalizedAt = now;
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
                // "has a ticket" is refused to the reporter of the error: the reply carries the error as it is now, so the operator page shows the ticket state
                return string.Equals(refusal, Reasons.HAS_TICKET, StringComparison.Ordinal) ? OperationResult<ErrorRecord>.Fail(refusal, current) : OperationResult<ErrorRecord>.Fail(refusal);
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
