using FSDEV.MOD.Emt.Emt.Workstations;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// All workstations in memory (≤ 200), loaded from ILP at the start and kept up to date by <see cref="WorkstationService"/> after every
/// successful write. Lookups by id, by code key (BR-01) and by create request id (NFR-07). Records are handed out as copies.
/// </summary>
public class WorkstationIndex
{
    private readonly object Lock = new();
    private readonly Dictionary<Guid, WorkstationRecord> ById = [];

    public int Count
    {
        get
        {
            lock (Lock)
            {
                return ById.Count;
            }
        }
    }

    public void Load(IEnumerable<WorkstationRecord> records)
    {
        lock (Lock)
        {
            ById.Clear();
            foreach (var record in records)
            {
                ById[record.Id] = record.Clone();
            }
        }
    }

    public void Set(WorkstationRecord record)
    {
        lock (Lock)
        {
            ById[record.Id] = record.Clone();
        }
    }

    public void Remove(Guid id)
    {
        lock (Lock)
        {
            _ = ById.Remove(id);
        }
    }

    public bool TryGet(Guid id, [NotNullWhen(true)] out WorkstationRecord? record)
    {
        lock (Lock)
        {
            record = ById.TryGetValue(id, out var found) ? found.Clone() : null;
            return record is not null;
        }
    }

    public bool TryGetByCodeKey(string codeKey, [NotNullWhen(true)] out WorkstationRecord? record)
    {
        lock (Lock)
        {
            record = ById.Values.FirstOrDefault(candidate => candidate.CodeKey == codeKey)?.Clone();
            return record is not null;
        }
    }

    public bool TryGetByCreateRequestId(string createRequestId, [NotNullWhen(true)] out WorkstationRecord? record)
    {
        lock (Lock)
        {
            record = createRequestId.Length == 0 ? null : ById.Values.FirstOrDefault(candidate => candidate.CreateRequestId == createRequestId)?.Clone();
            return record is not null;
        }
    }

    /// <summary>All workstations ordered by code (the default sort of the table).</summary>
    public List<WorkstationRecord> GetAll()
    {
        lock (Lock)
        {
            return ById.Values.OrderBy(record => record.CodeKey, StringComparer.Ordinal).Select(record => record.Clone()).ToList();
        }
    }

    /// <summary>FEATURE-2026-007: the workstations using the template, ordered by code.</summary>
    public List<WorkstationRecord> GetLinkedTo(Guid templateId)
    {
        lock (Lock)
        {
            return ById.Values
                .Where(record => record.TemplateId == templateId)
                .OrderBy(record => record.CodeKey, StringComparer.Ordinal)
                .Select(record => record.Clone())
                .ToList();
        }
    }

    /// <summary>FEATURE-2026-007: the number of workstations using the template.</summary>
    public int CountLinkedTo(Guid templateId)
    {
        lock (Lock)
        {
            return ById.Values.Count(record => record.TemplateId == templateId);
        }
    }

    /// <summary>
    /// The error codes of the active workstations the user is the current user of (FEATURE-2026-003, BR-05); several workstations (data
    /// written before BR-02) give the union (EX-07). null = the user is at no active workstation.
    /// </summary>
    public HashSet<Guid>? GetAssignedErrorCodeIds(Guid userId)
    {
        lock (Lock)
        {
            HashSet<Guid>? codeIds = null;
            foreach (var record in ById.Values)
            {
                if (record.Active && record.CurrentUserId == userId)
                {
                    codeIds ??= [];
                    codeIds.UnionWith(record.ErrorCodeIds);
                }
            }

            return codeIds;
        }
    }

    /// <summary>
    /// FEATURE-2026-006 (BR-01, BR-02): the active workstation the user is the current user of; the first by code when data written before
    /// BR-02 of FEATURE-2026-003 has several. Only reads, the same order as <see cref="TryGetOtherAssignedTo"/>.
    /// </summary>
    public bool TryGetAssignedTo(Guid userId, [NotNullWhen(true)] out WorkstationRecord? workstation) => GetAssignment(userId, out workstation) is not null;

    /// <summary>
    /// FEATURE-2026-006: <see cref="GetAssignedErrorCodeIds"/> and <see cref="TryGetAssignedTo"/> in one read under the lock, so a change of an
    /// admin between two reads cannot give the codes of one workstation and another workstation (the error would be stamped with the wrong one).
    /// </summary>
    /// <returns>The union of the codes as <see cref="GetAssignedErrorCodeIds"/>; null = the user is at no active workstation (then workstation is null).</returns>
    public HashSet<Guid>? GetAssignment(Guid userId, out WorkstationRecord? workstation)
    {
        lock (Lock)
        {
            var assigned = ById.Values
                .Where(candidate => candidate.Active && candidate.CurrentUserId == userId)
                .OrderBy(candidate => candidate.CodeKey, StringComparer.Ordinal)
                .ToList();
            workstation = assigned.FirstOrDefault()?.Clone();
            return assigned.Count == 0 ? null : assigned.SelectMany(record => record.ErrorCodeIds).ToHashSet();
        }
    }

    /// <summary>
    /// BR-02 (FEATURE-2026-003): another workstation — active or not (OQ-01) — the user is the current user of; the first by code.
    /// </summary>
    /// <param name="exceptWorkstationId">The workstation being saved, it does not count.</param>
    public bool TryGetOtherAssignedTo(Guid userId, Guid? exceptWorkstationId, [NotNullWhen(true)] out WorkstationRecord? other)
    {
        lock (Lock)
        {
            other = ById.Values
                .Where(candidate => candidate.CurrentUserId == userId && candidate.Id != exceptWorkstationId)
                .OrderBy(candidate => candidate.CodeKey, StringComparer.Ordinal)
                .FirstOrDefault()?.Clone();
            return other is not null;
        }
    }
}
