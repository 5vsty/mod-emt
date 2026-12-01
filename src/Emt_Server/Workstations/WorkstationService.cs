using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using WorkstationPermissions = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;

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
/// The business logic of the workstations. Every operation checks the permission of the calling user itself; the user always comes from
/// the session, never from the payload. Create, Edit and Delete need Read-Workstations as well (A-21, AC-44). A workstation only changes
/// after the new state was written to ILP successfully. Nothing here reads the facility structure (BR-03, AC-67).
/// </summary>
public class WorkstationService
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationService)}]";

    private readonly IWorkstationStore Store;
    private readonly WorkstationIndex Index;
    private readonly EmtPermissionService Permissions;
    private readonly IClock Clock;
    private readonly List<IWorkstationObserver> Observers = [];

    /// <summary>Own lock of the workstations, independent of the error part of EMT (05 § Performance & concurrency).</summary>
    private readonly SemaphoreSlim WriteLock = new(1, 1);

    public WorkstationConfig Config { get; }

    public WorkstationService(IWorkstationStore store, WorkstationIndex index, EmtPermissionService permissions, WorkstationConfig config, IClock clock)
    {
        Store = store;
        Index = index;
        Permissions = permissions;
        Config = config;
        Clock = clock;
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

        // defaults of 07 §3.3: Running, Active, no type
        var values = input with
        {
            TypeId = input.TypeId ?? string.Empty,
            Status = input.Status ?? WorkstationStatus.Running.ToWire(),
            Active = input.Active ?? true,
        };

        var errors = WorkstationValidator.Validate(values, Config, true);
        if (errors.Count > 0)
        {
            return WorkstationOperationResult<WorkstationCreateResult>.Invalid(errors);
        }

        var now = Clock.UtcNowMs;
        var userName = GetUserName(userId);
        _ = WorkstationStatusExtensions.TryParse(values.Status, out var status);

        WorkstationRecord record;
        WriteLock.Wait();
        try
        {
            // checked again under the lock, so two parallel requests with the same id create one workstation only
            if (Index.TryGetByCreateRequestId(clientRequestId, out created))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Ok(new WorkstationCreateResult(created, true));
            }

            var codeKey = CodeNormalizer.ToKey(values.Code);
            if (Index.TryGetByCodeKey(codeKey, out _))
            {
                return WorkstationOperationResult<WorkstationCreateResult>.Fail(Reasons.CODE_EXISTS, new ValidationError(WorkstationConstants.Fields.CODE, WorkstationConstants.MessageKeys.CODE_EXISTS));
            }

            record = new WorkstationRecord
            {
                Id = Guid.NewGuid(),
                Code = CodeNormalizer.Normalize(values.Code),
                CodeKey = codeKey,
                Name = Trim(values.Name),
                TypeId = values.TypeId!,
                Status = status,
                Active = values.Active!.Value,
                Position = values.Position,
                Description = Trim(values.Description),
                Responsible = Trim(values.Responsible),
                Notes = Trim(values.Notes),
                CreatedBy = userId,
                CreatedByName = userName,
                CreatedAt = now,
                ChangedBy = userId,
                ChangedByName = userName,
                ChangedAt = now,
                Version = 1,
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

            if (expectedVersion != current.Version)
            {
                return WorkstationOperationResult<WorkstationRecord>.Conflicted(current.ChangedByName);
            }

            // fields that were not sent keep their value; Position null removes the position
            var values = new WorkstationInput
            {
                Code = current.Code,
                Name = input.Name ?? current.Name,
                TypeId = input.TypeId ?? current.TypeId,
                Status = input.Status ?? current.Status.ToWire(),
                Active = input.Active ?? current.Active,
                Position = input.PositionSent ? input.Position : current.Position,
                PositionSent = input.PositionSent,
                PositionInvalid = input.PositionInvalid,
                Description = input.Description ?? current.Description,
                Responsible = input.Responsible ?? current.Responsible,
                Notes = input.Notes ?? current.Notes,
            };

            var errors = WorkstationValidator.Validate(values, Config, false, current.TypeId);
            if (errors.Count > 0)
            {
                return WorkstationOperationResult<WorkstationRecord>.Invalid(errors);
            }

            _ = WorkstationStatusExtensions.TryParse(values.Status, out var status);

            updated = current.Clone();
            updated.Name = Trim(values.Name);
            updated.TypeId = values.TypeId!;
            updated.Status = status;
            updated.Active = values.Active!.Value;
            updated.Position = values.Position;
            updated.Description = Trim(values.Description);
            updated.Responsible = Trim(values.Responsible);
            updated.Notes = Trim(values.Notes);
            updated.ChangedBy = userId;
            updated.ChangedByName = GetUserName(userId);
            updated.ChangedAt = Clock.UtcNowMs;
            updated.Version = current.Version + 1;
            updated.LastRequestId = clientRequestId;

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

    private string GetUserName(Guid userId) => Permissions.TryGetDisplayName(userId, out var name) ? name : userId.ToString();

    private static string Trim(string? text) => text?.Trim() ?? string.Empty;
}
