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
}
