using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Catalog;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using WorkstationPermissions = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using H = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.History;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// Gets told about every change of a workstation after it was written successfully (table rows, push messages).
/// An observer must not throw; a failing observer never fails the operation.
/// It is called while the service holds its write lock, so the observers see the changes in the order they were written
/// (an update and a delete running at the same time cannot be reported the other way round). An observer must therefore
/// not call back into <see cref="WorkstationService"/> and should return quickly.
/// </summary>
public interface IWorkstationObserver
{
    /// <param name="workstation">The workstation after the change; null when it was deleted.</param>
    void OnWorkstationChanged(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType);
}

public sealed record WorkstationSnapshot(List<WorkstationRecord> Workstations);

public sealed record WorkstationCreateResult(WorkstationRecord Workstation, bool Duplicate);

/// <summary>
/// The choices of the window: every error code of the catalog (with its Active flag), every user of UserManager and the Locations of
/// GroupManager sorted by name (FEATURE-2026-005). <see cref="LocationsAvailable"/> false = GroupManager could not be read, then
/// <see cref="Locations"/> is empty and the rest of the options is still valid.
/// <see cref="Logins"/> (FEATURE-2026-006): every login of UserManager, so the window can refuse a login that is taken before it creates the
/// account of a workstation; only filled for a user who may create or edit workstations, empty otherwise.
/// </summary>
public sealed record WorkstationOptions(List<ErrorCode> ErrorCodes, List<EmtUser> Users, IReadOnlyList<WorkstationLocation> Locations, bool LocationsAvailable, IReadOnlyList<string>? Logins = null);

/// <summary>
/// The business logic of the workstations. Every operation checks the permission of the calling user itself; the user always comes from
/// the session, never from the payload. Create, Edit and Delete need Read-Workstations as well (A-21, AC-44). A workstation only changes
/// after the new state was written to ILP successfully. Nothing here reads the facility structure (BR-03, AC-67).
/// FEATURE-2026-007: the type of a workstation and the templates of error codes (the template part is in WorkstationService.Templates.cs);
/// templates and workstations are written under the same lock.
/// </summary>
public partial class WorkstationService
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationService)}]";

    private readonly IWorkstationStore Store;
    private readonly WorkstationIndex Index;
    private readonly WorkstationTemplateIndex Templates;
    private readonly EmtPermissionService Permissions;
    private readonly IClock Clock;
    private readonly CatalogStore? Catalog;
    private readonly IErrorCodeGenerator? CodeGenerator;
    private readonly IWorkstationLocationDirectory? Locations;
    private readonly List<IWorkstationObserver> Observers = [];

    /// <summary>Own lock of the workstations, independent of the error part of EMT (05 § Performance & concurrency).</summary>
    private readonly SemaphoreSlim WriteLock = new(1, 1);

    public WorkstationConfig Config { get; }

    /// <param name="catalog">The error code catalog of EMT; null = no error codes are offered and the ids are not checked.</param>
    /// <param name="codeGenerator">
    /// Where the code of a new workstation comes from (the IdManager series <see cref="WorkstationConstants.CODE_PREFIX"/>); a code in the
    /// request is then ignored. null = the code of the request is used and checked (the behaviour before the IdManager).
    /// </param>
    /// <param name="locations">
    /// The Locations of GroupManager a workstation can refer to (FEATURE-2026-005). null = no locations are known: the options list none
    /// (LocationsAvailable false) and a newly set LocationId is rejected with <see cref="WorkstationConstants.MessageKeys.LOCATION_UNAVAILABLE"/>.
    /// </param>
    /// <param name="templates">FEATURE-2026-007: the templates loaded from the store; null = none yet (an empty index).</param>
    public WorkstationService(IWorkstationStore store, WorkstationIndex index, EmtPermissionService permissions, WorkstationConfig config, IClock clock, CatalogStore? catalog = null, IErrorCodeGenerator? codeGenerator = null,
        IWorkstationLocationDirectory? locations = null, WorkstationTemplateIndex? templates = null)
    {
        Store = store;
        Index = index;
        Templates = templates ?? new WorkstationTemplateIndex();
        Permissions = permissions;
        Config = config;
        Clock = clock;
        Catalog = catalog;
        CodeGenerator = codeGenerator;
        Locations = locations;
    }

    /// <summary>The current display name of a user, null when unknown (the detail JSON then falls back to the stored name).</summary>
    public string? ResolveUserName(Guid userId) => Permissions.TryGetDisplayName(userId, out var name) ? name : null;

    /// <summary>FEATURE-2026-007: the current name of a template, null when it does not exist (any more); TemplateName of the summary.</summary>
    public string? ResolveTemplateName(Guid templateId) => Templates.GetName(templateId);

    /// <summary>
    /// The names of the locations as GroupManager tells them now (null = unknown id), read once for one response: the summary and the
    /// detail show the current name, never a stored one (like DeviceManager's LocationName).
    /// </summary>
    public Func<Guid, string?> GetLocationNameResolver() => WorkstationLocationNames.CreateResolver(Locations);

    public WorkstationOperationResult<WorkstationOptions> GetOptions(Guid userId)
    {
        if (!CanRead(userId))
        {
            return WorkstationOperationResult<WorkstationOptions>.Fail(Reasons.FORBIDDEN);
        }

        // GroupManager not readable: no locations, the error codes and users are still answered
        IReadOnlyList<WorkstationLocation> locations = [];
        var locationsAvailable = Locations is not null && Locations.TryGetLocations(out locations);
        var sorted = locations
            .OrderBy(location => location.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(location => location.Id)
            .ToList();

        // the logins are only needed (and only shown) to whoever can create the account of a workstation
        var mayCreateAccount = Permissions.HasPermission(userId, WorkstationPermissions.CREATE) || Permissions.HasPermission(userId, WorkstationPermissions.EDIT);
        var logins = mayCreateAccount ? Permissions.GetAllLogins() : [];

        return WorkstationOperationResult<WorkstationOptions>.Ok(new WorkstationOptions(Catalog?.GetAll() ?? [], Permissions.GetAllUsers(), sorted, locationsAvailable, logins));
    }

    public void AddObserver(IWorkstationObserver observer) => Observers.Add(observer);

    public bool CanRead(Guid userId) => Permissions.HasPermission(userId, WorkstationPermissions.READ);

    /// <summary>Read and the given permission (Create, Edit or Delete).</summary>
    private bool CanReadAnd(Guid userId, string permission) => CanRead(userId) && Permissions.HasPermission(userId, permission);

    public WorkstationOperationResult<WorkstationSnapshot> GetSnapshot(Guid userId)
    {
        if (!CanRead(userId))
        {
            return WorkstationOperationResult<WorkstationSnapshot>.Fail(Reasons.FORBIDDEN);
        }

        return WorkstationOperationResult<WorkstationSnapshot>.Ok(new WorkstationSnapshot(Index.GetAll()));
    }

    public WorkstationOperationResult<WorkstationRecord> Get(Guid userId, Guid workstationId)
    {
        if (!CanRead(userId))
        {
            return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.FORBIDDEN);
        }

        return Index.TryGet(workstationId, out var workstation)
            ? WorkstationOperationResult<WorkstationRecord>.Ok(workstation)
            : WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.NOT_FOUND);
    }

    /// <param name="clientRequestId">The token of the request; a resent request returns the workstation it created (NFR-07).</param>
    public WorkstationOperationResult<WorkstationCreateResult> Create(Guid userId, string clientRequestId, WorkstationInput input)
    {
        if (!CanReadAnd(userId, WorkstationPermissions.CREATE))
        {
            return WorkstationOperationResult<WorkstationCreateResult>.Fail(Reasons.FORBIDDEN);
        }

        if (Index.TryGetByCreateRequestId(clientRequestId, out var created))
        {
            return WorkstationOperationResult<WorkstationCreateResult>.Ok(new WorkstationCreateResult(created, true));
        }

        // default of 07 §3.3: Active
        var values = input with { Active = input.Active ?? true };

        var errors = WorkstationValidator.Validate(values, CodeGenerator is null);
        // FEATURE-2026-007: type and template first (07 §3 #1–#8); hand-picked codes are checked as before (#9), the codes of a template are taken as they are
        if (CheckTypeAndTemplate(errors, input, values.TemplateId, values.ErrorCodeIds ?? [], values.CurrentUserId, null, out var type, out var template))
        {
            AddReferenceErrors(errors, template is null ? values.ErrorCodeIds ?? [] : [], values.CurrentUserId, null);
        }

        AddLocationError(errors, values.LocationId, null);
        if (errors.Count > 0)
        {
            return WorkstationOperationResult<WorkstationCreateResult>.Invalid(errors);
        }

        // BR-02 checked early as well, so the usual rejection does not use up a number of the IdManager; the check under the lock decides
        if (IsAssignedElsewhere(values.CurrentUserId, null, out var assigned))
        {
            return WorkstationOperationResult<WorkstationCreateResult>.UserAlreadyAssigned(assigned.Code, assigned.Name);
        }

        if (CodeGenerator is not null)
        {
            // drawn before the write lock (the IdManager may take a few seconds); a number lost by a later failure is only a gap
            if (!CodeGenerator.TryGenerate(out var generated))
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} No code from the IdManager, the workstation is not created");
                return WorkstationOperationResult<WorkstationCreateResult>.Fail(Reasons.UNAVAILABLE);
            }

            values = values with { Code = generated };
        }

        var now = Clock.UtcNowMs;
        var userName = GetUserName(userId);

        WorkstationRecord record;
        WriteLock.Wait();
        try
        {
            // checked again under the lock, so two parallel requests with the same id create one workstation only
            if (Index.TryGetByCreateRequestId(clientRequestId, out created))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Ok(new WorkstationCreateResult(created, true));
            }

            // BR-02 under the lock: two parallel saves cannot both assign the same user
            if (IsAssignedElsewhere(values.CurrentUserId, null, out assigned))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.UserAlreadyAssigned(assigned.Code, assigned.Name);
            }

            var codeKey = CodeNormalizer.ToKey(values.Code);
            if (Index.TryGetByCodeKey(codeKey, out _))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Fail(Reasons.CODE_EXISTS, new ValidationError(WorkstationConstants.Fields.CODE, WorkstationConstants.MessageKeys.CODE_EXISTS));
            }

            // the template may have been deleted while the code was drawn; under the lock it is read for good
            if (template is not null && !Templates.TryGet(template.Id, out template))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Invalid([new ValidationError(WorkstationConstants.Fields.TEMPLATE_ID, WorkstationConstants.MessageKeys.TEMPLATE_NOT_FOUND)]);
            }

            record = new WorkstationRecord
            {
                Id = Guid.NewGuid(),
                Code = CodeNormalizer.Normalize(values.Code),
                CodeKey = codeKey,
                Name = Trim(values.Name),
                Active = values.Active!.Value,
                Position = values.Position,
                Description = Trim(values.Description),
                // a workstation using a template has the codes of the template, in its order (07 §3)
                ErrorCodeIds = template is not null ? [.. template.ErrorCodeIds] : [.. values.ErrorCodeIds ?? []],
                CurrentUserId = values.CurrentUserId,
                LocationId = values.LocationId,
                Type = type,
                TemplateId = template?.Id,
                CreatedBy = userId,
                CreatedByName = userName,
                CreatedAt = now,
                ChangedBy = userId,
                ChangedByName = userName,
                ChangedAt = now,
                Version = 1,
                EditVersion = 1,
                History = [WorkstationHistoryEntry.Event(now, userId, userName, WorkstationConstants.History.EVENT_CREATED)],
                CreateRequestId = clientRequestId,
                LastRequestId = clientRequestId,
            };

            if (!Store.TryCreate(record))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Fail(Reasons.UNAVAILABLE);
            }

            Index.Set(record);

            // inside the lock: an update of this workstation cannot be reported before its creation
            Notify(record.Id, record, WorkstationChangeType.Created);
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Workstation {record.Code} ({record.Id}) created");
        return WorkstationOperationResult<WorkstationCreateResult>.Ok(new WorkstationCreateResult(record.Clone(), false));
    }

    /// <param name="clientRequestId">The token of the request; resending the last successful update does not write again (NFR-07).</param>
    /// <param name="expectedVersion">The version the user edited; another version means somebody else saved in between (BR-13).</param>
    public WorkstationOperationResult<WorkstationRecord> Update(Guid userId, string clientRequestId, Guid workstationId, long expectedVersion, WorkstationInput input)
    {
        if (!CanReadAnd(userId, WorkstationPermissions.EDIT))
        {
            return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationRecord updated;
        WriteLock.Wait();
        try
        {
            if (!Index.TryGet(workstationId, out var current))
            {
                return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.NOT_FOUND);
            }

            if (clientRequestId.Length > 0 && current.LastRequestId == clientRequestId)
            {
                return WorkstationOperationResult<WorkstationRecord>.Ok(current);
            }

            if (input.Code is not null && CodeNormalizer.ToKey(input.Code) != current.CodeKey)
            {
                return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.CODE_IMMUTABLE);
            }

            // FEATURE-2026-007 (05 ADR-03): a change written because the template changed raises Version but not EditVersion, so a window
            // opened before it still saves; a change of another user still is a conflict
            if (expectedVersion < current.GetEditVersion() || expectedVersion > current.Version)
            {
                return WorkstationOperationResult<WorkstationRecord>.Conflicted(ResolveUserName(current.ChangedBy) ?? current.ChangedByName);
            }

            // fields that were not sent keep their value; Position null removes the position
            var values = new WorkstationInput
            {
                Code = current.Code,
                Name = input.Name ?? current.Name,
                Active = input.Active ?? current.Active,
                Position = input.PositionSent ? input.Position : current.Position,
                PositionSent = input.PositionSent,
                PositionInvalid = input.PositionInvalid,
                Description = input.Description ?? current.Description,
                ErrorCodeIds = input.ErrorCodeIds ?? current.ErrorCodeIds,
                CurrentUserSent = input.CurrentUserSent,
                CurrentUserId = input.CurrentUserSent ? input.CurrentUserId : current.CurrentUserId,
                // not sent = kept (frontends before FEATURE-2026-005 do not know the field); null removes the location
                LocationSent = input.LocationSent,
                LocationId = input.LocationSent ? input.LocationId : current.LocationId,
                // FEATURE-2026-007: not sent = the workstation keeps its template (frontends before the template); null removes it
                TemplateSent = input.TemplateSent,
                TemplateId = input.TemplateSent ? input.TemplateId : current.TemplateId,
            };

            var errors = WorkstationValidator.Validate(values, false);
            if (CheckTypeAndTemplate(errors, input, values.TemplateId, values.ErrorCodeIds, values.CurrentUserId, current, out _, out var template))
            {
                AddReferenceErrors(errors, template is null ? values.ErrorCodeIds : [], values.CurrentUserId, current);
            }

            AddLocationError(errors, values.LocationId, current);
            if (errors.Count > 0)
            {
                return WorkstationOperationResult<WorkstationRecord>.Invalid(errors);
            }

            // BR-02 only when the user is newly set or changed: removing the user or keeping it is never checked (EX-07)
            if (values.CurrentUserId != current.CurrentUserId && IsAssignedElsewhere(values.CurrentUserId, current.Id, out var assigned))
            {
                return WorkstationOperationResult<WorkstationRecord>.UserAlreadyAssigned(assigned.Code, assigned.Name);
            }

            updated = current.Clone();
            updated.Name = Trim(values.Name);
            updated.Active = values.Active!.Value;
            updated.Position = values.Position;
            updated.Description = Trim(values.Description);
            // a workstation using a template has the codes of the template, in its order (07 §3)
            updated.ErrorCodeIds = template is not null ? [.. template.ErrorCodeIds] : [.. values.ErrorCodeIds];
            updated.TemplateId = template?.Id;
            updated.CurrentUserId = values.CurrentUserId;
            updated.LocationId = values.LocationId;
            updated.ChangedBy = userId;
            updated.ChangedByName = GetUserName(userId);
            updated.ChangedAt = Clock.UtcNowMs;
            updated.Version = current.Version + 1;
            updated.EditVersion = updated.Version;
            updated.LastRequestId = clientRequestId;

            // a save that changes nothing visible adds no entry
            var changes = DescribeChanges(current, updated);
            if (changes.Count > 0)
            {
                updated.History = AppendHistory(current, WorkstationHistoryEntry.FieldChanges(updated.ChangedAt, userId, updated.ChangedByName, changes));
            }

            if (!Store.TryUpdate(updated))
            {
                return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.UNAVAILABLE);
            }

            Index.Set(updated);

            // inside the lock: a delete running at the same time is reported after this update, not before it
            Notify(updated.Id, updated, WorkstationChangeType.Updated);
        }
        finally
        {
            _ = WriteLock.Release();
        }

        return WorkstationOperationResult<WorkstationRecord>.Ok(updated.Clone());
    }

    /// <summary>
    /// FEATURE-2026-006: gives a workstation its account. The window creates the workstation first, then the account in UserManager (login =
    /// code), then sends its id here. Allowed with Read and Create or Edit, so that whoever may create a workstation can finish it; it only
    /// ever sets a user on a workstation that has none (or sets the same one again), so it cannot be used to change the account.
    /// No expected version: nothing but the user is touched.
    /// </summary>
    public WorkstationOperationResult<WorkstationRecord> AssignAccount(Guid userId, string clientRequestId, Guid workstationId, Guid accountUserId)
    {
        if (!CanRead(userId) || !(Permissions.HasPermission(userId, WorkstationPermissions.CREATE) || Permissions.HasPermission(userId, WorkstationPermissions.EDIT)))
        {
            return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationRecord updated;
        WriteLock.Wait();
        try
        {
            if (!Index.TryGet(workstationId, out var current))
            {
                return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.NOT_FOUND);
            }

            // FEATURE-2026-007 (05 ADR-05): only a workstation of type EMT has an account
            if (current.Type != WorkstationConstants.Types.EMT)
            {
                return WorkstationOperationResult<WorkstationRecord>.Invalid([new ValidationError(WorkstationConstants.Fields.CURRENT_USER_ID, WorkstationConstants.MessageKeys.ACCOUNT_NOT_ALLOWED)]);
            }

            if ((clientRequestId.Length > 0 && current.LastRequestId == clientRequestId) || current.CurrentUserId == accountUserId)
            {
                return WorkstationOperationResult<WorkstationRecord>.Ok(current);
            }

            if (current.CurrentUserId is not null)
            {
                return WorkstationOperationResult<WorkstationRecord>.Invalid([new ValidationError(WorkstationConstants.Fields.CURRENT_USER_ID, WorkstationConstants.MessageKeys.ACCOUNT_ALREADY_SET)]);
            }

            var errors = new List<ValidationError>();
            AddReferenceErrors(errors, [], accountUserId, current);
            if (errors.Count > 0)
            {
                return WorkstationOperationResult<WorkstationRecord>.Invalid(errors);
            }

            if (IsAssignedElsewhere(accountUserId, current.Id, out var assigned))
            {
                return WorkstationOperationResult<WorkstationRecord>.UserAlreadyAssigned(assigned.Code, assigned.Name);
            }

            updated = current.Clone();
            updated.CurrentUserId = accountUserId;
            updated.ChangedBy = userId;
            updated.ChangedByName = GetUserName(userId);
            updated.ChangedAt = Clock.UtcNowMs;
            updated.Version = current.Version + 1;
            updated.EditVersion = updated.Version;
            updated.LastRequestId = clientRequestId;
            updated.History = AppendHistory(current, WorkstationHistoryEntry.FieldChanges(updated.ChangedAt, userId, updated.ChangedByName, DescribeChanges(current, updated)));

            if (!Store.TryUpdate(updated))
            {
                return WorkstationOperationResult<WorkstationRecord>.Fail(Reasons.UNAVAILABLE);
            }

            Index.Set(updated);
            Notify(updated.Id, updated, WorkstationChangeType.Updated);
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Account {accountUserId} assigned to workstation {updated.Code} ({updated.Id})");
        return WorkstationOperationResult<WorkstationRecord>.Ok(updated.Clone());
    }

    public WorkstationOperationResult<Guid> Delete(Guid userId, Guid workstationId)
    {
        if (!CanReadAnd(userId, WorkstationPermissions.DELETE))
        {
            return WorkstationOperationResult<Guid>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationRecord deleted;
        WriteLock.Wait();
        try
        {
            if (!Index.TryGet(workstationId, out var current))
            {
                return WorkstationOperationResult<Guid>.Fail(Reasons.NOT_FOUND);
            }

            if (!Store.TryDelete(workstationId))
            {
                return WorkstationOperationResult<Guid>.Fail(Reasons.UNAVAILABLE);
            }

            Index.Remove(workstationId);
            deleted = current;
            Notify(workstationId, null, WorkstationChangeType.Deleted);
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Workstation {deleted.Code} ({deleted.Id}) deleted");
        return WorkstationOperationResult<Guid>.Ok(workstationId);
    }

    private void Notify(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType)
    {
        foreach (var observer in Observers)
        {
            try
            {
                observer.OnWorkstationChanged(workstationId, workstation?.Clone(), changeType);
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Observer {observer.GetType().Name} failed for workstation {workstationId}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The name stored with the audit. Empty when UserManager does not know the user: the id is in CreatedBy / ChangedBy anyway, and the
    /// detail looks the name up again when it is read (storing the id as the name made the window show a guid).
    /// </summary>
    private string GetUserName(Guid userId) => ResolveUserName(userId) ?? string.Empty;

    /// <summary>
    /// A newly added error code has to exist in the catalog and be active; codes the workstation already has are kept even when they
    /// were deactivated since. No code can be added beyond the limit; a workstation that has more from before the limit can still be
    /// saved with the same or fewer of its codes. A newly set user has to be known to UserManager.
    /// </summary>
    private void AddReferenceErrors(List<ValidationError> errors, IReadOnlyCollection<Guid> errorCodeIds, Guid? currentUserId, WorkstationRecord? current)
    {
        if (errorCodeIds.Count > WorkstationConstants.Limits.ERROR_CODES_MAX && errorCodeIds.Any(codeId => current?.ErrorCodeIds.Contains(codeId) != true))
        {
            errors.Add(new ValidationError(WorkstationConstants.Fields.ERROR_CODE_IDS, WorkstationConstants.MessageKeys.ERROR_CODES_TOO_MANY));
        }

        if (Catalog is not null)
        {
            foreach (var codeId in errorCodeIds)
            {
                if (current?.ErrorCodeIds.Contains(codeId) == true)
                {
                    continue;
                }

                if (!Catalog.TryGet(codeId, out var code) || !code.Active)
                {
                    errors.Add(new ValidationError(WorkstationConstants.Fields.ERROR_CODE_IDS, WorkstationConstants.MessageKeys.ERROR_CODE_UNKNOWN));
                    break;
                }
            }
        }

        if (currentUserId is Guid userId && userId != current?.CurrentUserId && ResolveUserName(userId) is null)
        {
            errors.Add(new ValidationError(WorkstationConstants.Fields.CURRENT_USER_ID, WorkstationConstants.MessageKeys.USER_UNKNOWN));
        }
    }

    /// <summary>
    /// FEATURE-2026-007 (07 §3 #1–#8, 05 ADR-01, ADR-03, ADR-05): the type and the template of the workstation the request leads to.
    /// Only a workstation of type EMT has error codes, a template and (on create) an account. A workstation using a template gets the codes
    /// of the template: codes sent next to it have to be the same set. The first rule that applies adds its error.
    /// </summary>
    /// <param name="input">The request as it was sent (what was sent and what not).</param>
    /// <param name="templateId">The template the workstation will use (for an update: the request merged over the current value).</param>
    /// <param name="errorCodeIds">The codes the workstation will have (merged likewise).</param>
    /// <param name="currentUserId">The user the workstation will have (merged likewise).</param>
    /// <param name="current">The workstation before the update; null on create.</param>
    /// <param name="type">The type of the workstation (the default when the request was rejected).</param>
    /// <param name="template">The template the workstation will use; null = none (or the request was rejected).</param>
    /// <returns>false = one of these rules rejected the request; the codes and the user are then not checked any further.</returns>
    private bool CheckTypeAndTemplate(List<ValidationError> errors, WorkstationInput input, Guid? templateId, IReadOnlyCollection<Guid> errorCodeIds, Guid? currentUserId, WorkstationRecord? current,
        out string type, out WorkstationTemplateRecord? template)
    {
        template = null;

        if (current is null)
        {
            if (WorkstationValidator.ValidateCreateType(input, out type) is ValidationError typeError)
            {
                errors.Add(typeError);
                return false;
            }
        }
        else
        {
            type = current.Type;

            // not sent (or null) = kept; the type never changes (BR-04, EX-20)
            if (input.Type is not null && !string.Equals(input.Type, current.Type, StringComparison.Ordinal))
            {
                errors.Add(new ValidationError(WorkstationConstants.Fields.TYPE, WorkstationConstants.MessageKeys.TYPE_IMMUTABLE));
                return false;
            }
        }

        if (type != WorkstationConstants.Types.EMT)
        {
            var count = errors.Count;
            if (errorCodeIds.Count > 0)
            {
                errors.Add(new ValidationError(WorkstationConstants.Fields.ERROR_CODE_IDS, WorkstationConstants.MessageKeys.ERROR_CODES_NOT_ALLOWED));
            }

            if (templateId is not null)
            {
                errors.Add(new ValidationError(WorkstationConstants.Fields.TEMPLATE_ID, WorkstationConstants.MessageKeys.TEMPLATE_NOT_ALLOWED));
            }

            if (current is null && currentUserId is not null)
            {
                errors.Add(new ValidationError(WorkstationConstants.Fields.CURRENT_USER_ID, WorkstationConstants.MessageKeys.ACCOUNT_NOT_ALLOWED));
            }

            return errors.Count == count;
        }

        if (templateId is not Guid id)
        {
            return true;
        }

        // also when the workstation keeps a template that was deleted meanwhile (EX-06)
        if (!Templates.TryGet(id, out template))
        {
            errors.Add(new ValidationError(WorkstationConstants.Fields.TEMPLATE_ID, WorkstationConstants.MessageKeys.TEMPLATE_NOT_FOUND));
            return false;
        }

        // compared as sets: a client that sends the codes in another order is fine (EX-17)
        if (input.ErrorCodeIds is not null && !input.ErrorCodeIds.ToHashSet().SetEquals(template.ErrorCodeIds))
        {
            errors.Add(new ValidationError(WorkstationConstants.Fields.ERROR_CODE_IDS, WorkstationConstants.MessageKeys.ERROR_CODES_FROM_TEMPLATE));
            template = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// FEATURE-2026-005: a newly set or changed location has to be one of the Locations of GroupManager. Removing the location or keeping
    /// the stored id is never checked, so a workstation whose location was deleted in GroupManager can still be saved (like DeviceManager).
    /// </summary>
    private void AddLocationError(List<ValidationError> errors, Guid? locationId, WorkstationRecord? current)
    {
        if (locationId is not Guid id || id == current?.LocationId)
        {
            return;
        }

        if (Locations is null || !Locations.TryGetLocations(out var locations))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX}[{nameof(AddLocationError)}] Location {id} cannot be checked, the locations of GroupManager are not available");
            errors.Add(new ValidationError(WorkstationConstants.Fields.LOCATION_ID, WorkstationConstants.MessageKeys.LOCATION_UNAVAILABLE));
            return;
        }

        if (!locations.Any(location => location.Id == id))
        {
            errors.Add(new ValidationError(WorkstationConstants.Fields.LOCATION_ID, WorkstationConstants.MessageKeys.LOCATION_NOT_FOUND));
        }
    }

    /// <summary>
    /// BR-02 (FEATURE-2026-003): a user is the current user of one workstation at most. Every other workstation counts, an inactive one
    /// as well (OQ-01), so switching a workstation on again cannot give a user two workstations.
    /// </summary>
    /// <param name="userId">The user to be set; null (no user) is never assigned elsewhere.</param>
    private bool IsAssignedElsewhere(Guid? userId, Guid? exceptWorkstationId, [NotNullWhen(true)] out WorkstationRecord? other)
    {
        other = null;
        if (userId is not Guid user || !Index.TryGetOtherAssignedTo(user, exceptWorkstationId, out other))
        {
            return false;
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(IsAssignedElsewhere)}] User {user} is not assigned: already the current user of workstation {other.Code}");
        return true;
    }

    // ---- history ----

    /// <summary>The fields the window shows that differ, with the values as they read at this moment.</summary>
    internal List<WorkstationHistoryChange> DescribeChanges(WorkstationRecord before, WorkstationRecord after)
    {
        var changes = new List<WorkstationHistoryChange>();

        void AddIfDifferent(string field, string oldValue, string newValue)
        {
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                changes.Add(new WorkstationHistoryChange(field, oldValue, newValue));
            }
        }

        AddIfDifferent(H.NAME, before.Name, after.Name);
        AddIfDifferent(H.ACTIVE, before.Active.ToString(), after.Active.ToString());
        AddIfDifferent(H.POSITION, FormatPosition(before.Position), FormatPosition(after.Position));
        AddIfDifferent(H.DESCRIPTION, before.Description, after.Description);

        // FEATURE-2026-007: compared by id, written with the names the templates have now (07 §6)
        if (before.TemplateId != after.TemplateId)
        {
            changes.Add(new WorkstationHistoryChange(H.TEMPLATE, FormatTemplate(before.TemplateId), FormatTemplate(after.TemplateId)));
        }

        if (!before.ErrorCodeIds.ToHashSet().SetEquals(after.ErrorCodeIds))
        {
            changes.Add(new WorkstationHistoryChange(H.ERROR_CODES, FormatErrorCodes(before.ErrorCodeIds), FormatErrorCodes(after.ErrorCodeIds)));
        }

        if (before.CurrentUserId != after.CurrentUserId)
        {
            changes.Add(new WorkstationHistoryChange(H.CURRENT_USER, FormatUser(before.CurrentUserId), FormatUser(after.CurrentUserId)));
        }

        // FEATURE-2026-005: compared by id, written with the names (DeviceManager's history of LocationId)
        if (before.LocationId != after.LocationId)
        {
            var locationName = GetLocationNameResolver();
            changes.Add(new WorkstationHistoryChange(H.LOCATION, FormatLocation(before.LocationId, locationName), FormatLocation(after.LocationId, locationName)));
        }

        return changes;
    }

    /// <summary>
    /// The history with the new entry, the oldest dropped beyond <see cref="H.MAX_ENTRIES"/>. A workstation saved before the history
    /// existed starts with the entries shown for it until now (its creation, its last change), so they are not lost.
    /// </summary>
    private static List<WorkstationHistoryEntry> AppendHistory(WorkstationRecord current, WorkstationHistoryEntry entry)
    {
        var history = current.History.Count > 0 ? [.. current.History] : Enumerable.Reverse(current.GetShownHistory()).ToList();
        history.Add(entry);
        return history.Count > H.MAX_ENTRIES ? history.Skip(history.Count - H.MAX_ENTRIES).ToList() : history;
    }

    /// <summary>"Hall / floor (X …, Y …)": the label alone would not show a move within the same hall and floor; '' = not placed.</summary>
    private string FormatPosition(WorkstationPosition? position)
    {
        if (position is null)
        {
            return string.Empty;
        }

        var coordinates = string.Create(CultureInfo.InvariantCulture, $"X {position.X:0.#}, Y {position.Y:0.#}");
        var label = Config.GetHallFloorLabel(position);
        return label.Length > 0 ? $"{label} ({coordinates})" : coordinates;
    }

    /// <summary>The codes of the catalog, sorted; a code no longer in the catalog is the translation key of "removed error code".</summary>
    private string FormatErrorCodes(IEnumerable<Guid> ids) =>
        string.Join(", ", ids
            .Select(id => Catalog is not null && Catalog.TryGet(id, out var code) ? code.Code : "WORKSTATION_ERROR_CODE_REMOVED")
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase));

    /// <summary>The name of the user at this moment; '' = nobody, the key of "unknown user" when UserManager does not know the user.</summary>
    private string FormatUser(Guid? userId) => userId is Guid id ? ResolveUserName(id) ?? H.UNKNOWN_USER : string.Empty;

    /// <summary>The name of the location at this moment; '' = none, the id when GroupManager does not know it (or has no name for it).</summary>
    private static string FormatLocation(Guid? locationId, Func<Guid, string?> locationName) =>
        locationId is Guid id ? locationName(id) is { Length: > 0 } name ? name : id.ToString() : string.Empty;

    /// <summary>FEATURE-2026-007: the name of the template at this moment; '' = none, the id when the template is not known (any more).</summary>
    private string FormatTemplate(Guid? templateId) => templateId is Guid id ? Templates.GetName(id) ?? id.ToString() : string.Empty;

    private static string Trim(string? text) => text?.Trim() ?? string.Empty;
}
