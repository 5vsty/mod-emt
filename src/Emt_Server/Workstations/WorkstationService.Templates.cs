using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using H = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.History;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using TemplateLimits = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.TemplateLimits;
using WorkstationPermissions = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>A template and the number of workstations using it when it was read.</summary>
public sealed record WorkstationTemplateInfo(WorkstationTemplateRecord Template, int WorkstationCount);

/// <summary><see cref="Duplicate"/> = the request was sent before, the template is the one it created.</summary>
public sealed record WorkstationTemplateCreateResult(WorkstationTemplateRecord Template, int WorkstationCount, bool Duplicate);

/// <summary>The template after the change and the workstations written again because of it ([] for a rename only).</summary>
public sealed record WorkstationTemplateUpdateResult(WorkstationTemplateRecord Template, int WorkstationCount, IReadOnlyList<Guid> AffectedWorkstationIds);

/// <summary>The deleted template and the workstations that lost it (they keep their codes).</summary>
public sealed record WorkstationTemplateDeleteResult(Guid TemplateId, IReadOnlyList<Guid> AffectedWorkstationIds);

/// <summary>
/// FEATURE-2026-007: the templates of error codes (05 ADR-02, ADR-03; 07 §2.2). They are written under the same lock as the workstations.
/// When a template changes its codes or is deleted, the template and every workstation using it are written in one change request, and
/// the indexes change only after it succeeded (NFR-06). A workstation written that way gets a new Version but keeps its EditVersion, and
/// an entry in its history with the user who changed the template (BR-16). The template has no history of its own and no version check
/// (EX-14: the later save wins).
/// </summary>
public partial class WorkstationService
{
    public WorkstationOperationResult<List<WorkstationTemplateInfo>> GetTemplates(Guid userId)
    {
        if (!CanRead(userId))
        {
            return WorkstationOperationResult<List<WorkstationTemplateInfo>>.Fail(Reasons.FORBIDDEN);
        }

        return WorkstationOperationResult<List<WorkstationTemplateInfo>>.Ok(Templates.GetAll().Select(template => new WorkstationTemplateInfo(template, Index.CountLinkedTo(template.Id))).ToList());
    }

    /// <summary>
    /// "Save as template…": allowed with Read and Create or Edit, the backend does not know whether the window creates or edits a workstation
    /// (05 § Security). Every code of a new template is a new code: it has to exist and be active (BR-08).
    /// </summary>
    /// <param name="clientRequestId">The token of the request; a resent request returns the template it created.</param>
    /// <param name="name">null = not sent (rejected like an empty name).</param>
    /// <param name="errorCodeIds">null = not sent (rejected like no code); duplicates are dropped.</param>
    public WorkstationOperationResult<WorkstationTemplateCreateResult> CreateTemplate(Guid userId, string clientRequestId, string? name, IReadOnlyCollection<Guid>? errorCodeIds)
    {
        if (!CanRead(userId) || !(Permissions.HasPermission(userId, WorkstationPermissions.CREATE) || Permissions.HasPermission(userId, WorkstationPermissions.EDIT)))
        {
            return WorkstationOperationResult<WorkstationTemplateCreateResult>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationTemplateRecord template;
        WriteLock.Wait();
        try
        {
            if (Templates.TryGetByCreateRequestId(clientRequestId, out var created))
            {
                return WorkstationOperationResult<WorkstationTemplateCreateResult>.Ok(new WorkstationTemplateCreateResult(created, Index.CountLinkedTo(created.Id), true));
            }

            var trimmed = Trim(name);
            var codes = (errorCodeIds ?? []).Distinct().ToList();
            var errors = new List<ValidationError>();
            AddTemplateNameErrors(errors, trimmed, null);
            AddTemplateCodeErrors(errors, codes, null);
            if (errors.Count > 0)
            {
                return WorkstationOperationResult<WorkstationTemplateCreateResult>.Invalid(errors);
            }

            var now = Clock.UtcNowMs;
            var userName = GetUserName(userId);
            template = new WorkstationTemplateRecord
            {
                Id = Guid.NewGuid(),
                Name = trimmed,
                NameKey = WorkstationTemplateRecord.ToNameKey(trimmed),
                ErrorCodeIds = codes,
                CreatedBy = userId,
                CreatedByName = userName,
                CreatedAt = now,
                ChangedBy = userId,
                ChangedByName = userName,
                ChangedAt = now,
                Version = 1,
                CreateRequestId = clientRequestId,
            };

            if (!Store.TryCreateTemplate(template))
            {
                return WorkstationOperationResult<WorkstationTemplateCreateResult>.Fail(Reasons.UNAVAILABLE);
            }

            Templates.Set(template);
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(CreateTemplate)}] Template {template.Name} ({template.Id}) created with {template.ErrorCodeIds.Count} error codes");
        return WorkstationOperationResult<WorkstationTemplateCreateResult>.Ok(new WorkstationTemplateCreateResult(template.Clone(), 0, false));
    }

    /// <summary>
    /// Renames the template and/or changes its codes; needs Read and Edit. A rename writes no workstation and adds no history (BR-13), the
    /// workstations using the template are only reported again so their summary shows the new name. New codes (not yet in the template)
    /// have to exist and be active, codes the template has are kept even when they were deactivated since (BR-17). The same codes again
    /// (as a set) and the same name write nothing.
    /// </summary>
    /// <param name="name">null = the name is not changed.</param>
    /// <param name="errorCodeIds">null = the codes are not changed; duplicates are dropped.</param>
    public WorkstationOperationResult<WorkstationTemplateUpdateResult> UpdateTemplate(Guid userId, Guid templateId, string? name, IReadOnlyCollection<Guid>? errorCodeIds)
    {
        if (!CanReadAnd(userId, WorkstationPermissions.EDIT))
        {
            return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationTemplateRecord updated;
        List<WorkstationRecord> written;
        bool renamed;
        WriteLock.Wait();
        try
        {
            if (!Templates.TryGet(templateId, out var current))
            {
                return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Fail(Reasons.NOT_FOUND);
            }

            var errors = new List<ValidationError>();
            var newName = name is null ? null : Trim(name);
            if (newName is not null)
            {
                AddTemplateNameErrors(errors, newName, templateId);
            }

            var newCodes = errorCodeIds?.Distinct().ToList();
            if (newCodes is not null)
            {
                AddTemplateCodeErrors(errors, newCodes, current);
            }

            if (errors.Count > 0)
            {
                return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Invalid(errors);
            }

            renamed = newName is not null && !string.Equals(newName, current.Name, StringComparison.Ordinal);
            var codesChanged = newCodes is not null && !newCodes.ToHashSet().SetEquals(current.ErrorCodeIds);
            if (!renamed && !codesChanged)
            {
                return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Ok(new WorkstationTemplateUpdateResult(current, Index.CountLinkedTo(templateId), []));
            }

            var now = Clock.UtcNowMs;
            var userName = GetUserName(userId);
            updated = current.Clone();
            if (renamed)
            {
                updated.Name = newName!;
                updated.NameKey = WorkstationTemplateRecord.ToNameKey(newName);
            }

            if (codesChanged)
            {
                updated.ErrorCodeIds = newCodes!;
            }

            updated.ChangedBy = userId;
            updated.ChangedByName = userName;
            updated.ChangedAt = now;
            updated.Version = current.Version + 1;

            // the workstations that already have the new codes are not written (05 ADR-03)
            var linked = Index.GetLinkedTo(templateId);
            var codes = updated.ErrorCodeIds;
            written = codesChanged
                ? linked
                    .Where(workstation => !workstation.ErrorCodeIds.ToHashSet().SetEquals(codes))
                    .Select(workstation => CreatePropagated(workstation, userId, userName, now, copy => copy.ErrorCodeIds = [.. codes], new WorkstationHistoryChange(H.TEMPLATE_SOURCE, string.Empty, updated.Name)))
                    .ToList()
                : [];

            if (!Store.TryApplyTemplateChange(updated, false, written))
            {
                return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Fail(Reasons.UNAVAILABLE);
            }

            Templates.Set(updated);
            foreach (var workstation in written)
            {
                Index.Set(workstation);
                Notify(workstation.Id, workstation, WorkstationChangeType.Updated);
            }

            if (renamed)
            {
                // not written, same Version: only the summary changes (TemplateName, 07 §2.1)
                var writtenIds = written.Select(workstation => workstation.Id).ToHashSet();
                foreach (var workstation in linked.Where(workstation => !writtenIds.Contains(workstation.Id)))
                {
                    Notify(workstation.Id, workstation, WorkstationChangeType.Updated);
                }
            }
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(UpdateTemplate)}] Template {updated.Name} ({updated.Id}) {(renamed ? "renamed" : "changed")}, {written.Count} workstations written");
        return WorkstationOperationResult<WorkstationTemplateUpdateResult>.Ok(new WorkstationTemplateUpdateResult(updated.Clone(), Index.CountLinkedTo(templateId), written.Select(workstation => workstation.Id).ToList()));
    }

    /// <summary>
    /// Deletes the template; needs Read and Edit. Every workstation using it keeps its codes without a template (BR-12) and gets an entry
    /// "Template: T → ''" with the user who deleted the template.
    /// </summary>
    public WorkstationOperationResult<WorkstationTemplateDeleteResult> DeleteTemplate(Guid userId, Guid templateId)
    {
        if (!CanReadAnd(userId, WorkstationPermissions.EDIT))
        {
            return WorkstationOperationResult<WorkstationTemplateDeleteResult>.Fail(Reasons.FORBIDDEN);
        }

        WorkstationTemplateRecord deleted;
        List<WorkstationRecord> written;
        WriteLock.Wait();
        try
        {
            if (!Templates.TryGet(templateId, out var current))
            {
                return WorkstationOperationResult<WorkstationTemplateDeleteResult>.Fail(Reasons.NOT_FOUND);
            }

            var now = Clock.UtcNowMs;
            var userName = GetUserName(userId);

            // the history is written while the template still has its name
            written = Index.GetLinkedTo(templateId)
                .Select(workstation => CreatePropagated(workstation, userId, userName, now, copy => copy.TemplateId = null))
                .ToList();

            if (!Store.TryApplyTemplateChange(current, true, written))
            {
                return WorkstationOperationResult<WorkstationTemplateDeleteResult>.Fail(Reasons.UNAVAILABLE);
            }

            Templates.Remove(templateId);
            foreach (var workstation in written)
            {
                Index.Set(workstation);
                Notify(workstation.Id, workstation, WorkstationChangeType.Updated);
            }

            deleted = current;
        }
        finally
        {
            _ = WriteLock.Release();
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX}[{nameof(DeleteTemplate)}] Template {deleted.Name} ({deleted.Id}) deleted, {written.Count} workstations keep their error codes without it");
        return WorkstationOperationResult<WorkstationTemplateDeleteResult>.Ok(new WorkstationTemplateDeleteResult(templateId, written.Select(workstation => workstation.Id).ToList()));
    }

    /// <summary>
    /// A workstation written because its template changed: Version + 1 (pushes and the order in the frontend store stay right), EditVersion
    /// kept (a window opened before still saves, 05 ADR-03), the audit and the history with the user who changed the template.
    /// </summary>
    /// <param name="change">What the template changes on the workstation.</param>
    /// <param name="extra">History changes next to the ones of <see cref="DescribeChanges"/>.</param>
    private WorkstationRecord CreatePropagated(WorkstationRecord current, Guid userId, string userName, long now, Action<WorkstationRecord> change, params WorkstationHistoryChange[] extra)
    {
        var updated = current.Clone();
        change(updated);
        updated.ChangedBy = userId;
        updated.ChangedByName = userName;
        updated.ChangedAt = now;
        updated.Version = current.Version + 1;
        updated.EditVersion = current.GetEditVersion();

        var changes = DescribeChanges(current, updated);
        changes.AddRange(extra);
        updated.History = AppendHistory(current, WorkstationHistoryEntry.FieldChanges(now, userId, userName, changes));
        return updated;
    }

    /// <summary>Name trimmed: 1–100 characters, unique regardless of the case (the template itself excepted).</summary>
    private void AddTemplateNameErrors(List<ValidationError> errors, string trimmedName, Guid? exceptTemplateId)
    {
        if (trimmedName.Length == 0)
        {
            errors.Add(new ValidationError(Fields.NAME, Keys.TEMPLATE_NAME_REQUIRED));
        }
        else if (trimmedName.Length > TemplateLimits.NAME_MAX_LENGTH)
        {
            errors.Add(new ValidationError(Fields.NAME, Keys.TEMPLATE_NAME_TOO_LONG));
        }
        else if (Templates.TryGetByNameKey(WorkstationTemplateRecord.ToNameKey(trimmedName), exceptTemplateId, out _))
        {
            errors.Add(new ValidationError(Fields.NAME, Keys.TEMPLATE_NAME_EXISTS));
        }
    }

    /// <summary>
    /// 1–8 codes. A code the template does not have yet (every code of a new one) has to exist in the catalog and be active; a code it has
    /// is kept even when it was deactivated or removed since (BR-08, BR-17).
    /// </summary>
    private void AddTemplateCodeErrors(List<ValidationError> errors, List<Guid> codes, WorkstationTemplateRecord? current)
    {
        if (codes.Count < TemplateLimits.ERROR_CODES_MIN)
        {
            errors.Add(new ValidationError(Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_REQUIRED));
            return;
        }

        if (codes.Count > TemplateLimits.ERROR_CODES_MAX)
        {
            errors.Add(new ValidationError(Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_TOO_MANY));
        }

        if (Catalog is null)
        {
            return;
        }

        foreach (var codeId in codes)
        {
            if (current?.ErrorCodeIds.Contains(codeId) == true)
            {
                continue;
            }

            if (!Catalog.TryGet(codeId, out var code) || !code.Active)
            {
                errors.Add(new ValidationError(Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN));
                break;
            }
        }
    }
}
