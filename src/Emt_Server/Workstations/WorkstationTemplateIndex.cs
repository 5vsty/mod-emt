using FSDEV.MOD.Emt.Emt.Workstations;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// FEATURE-2026-007 (05 ADR-02): every template of error codes in memory (≤ 50, A-03), loaded from ILP at the start next to the
/// <see cref="WorkstationIndex"/> and kept up to date by <see cref="WorkstationService"/> after every successful write. Lookups by id, by
/// name key and by create request id. Records are handed out as copies.
/// </summary>
public class WorkstationTemplateIndex
{
    private readonly object Lock = new();
    private readonly Dictionary<Guid, WorkstationTemplateRecord> ById = [];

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

    public void Load(IEnumerable<WorkstationTemplateRecord> templates)
    {
        lock (Lock)
        {
            ById.Clear();
            foreach (var template in templates)
            {
                ById[template.Id] = template.Clone();
            }
        }
    }

    public void Set(WorkstationTemplateRecord template)
    {
        lock (Lock)
        {
            ById[template.Id] = template.Clone();
        }
    }

    public void Remove(Guid id)
    {
        lock (Lock)
        {
            _ = ById.Remove(id);
        }
    }

    public bool TryGet(Guid id, [NotNullWhen(true)] out WorkstationTemplateRecord? template)
    {
        lock (Lock)
        {
            template = ById.TryGetValue(id, out var found) ? found.Clone() : null;
            return template is not null;
        }
    }

    /// <summary>The template with this name key (<see cref="WorkstationTemplateRecord.ToNameKey"/>) other than <paramref name="exceptId"/>.</summary>
    public bool TryGetByNameKey(string nameKey, Guid? exceptId, [NotNullWhen(true)] out WorkstationTemplateRecord? template)
    {
        lock (Lock)
        {
            template = ById.Values.FirstOrDefault(candidate => candidate.NameKey == nameKey && candidate.Id != exceptId)?.Clone();
            return template is not null;
        }
    }

    public bool TryGetByCreateRequestId(string createRequestId, [NotNullWhen(true)] out WorkstationTemplateRecord? template)
    {
        lock (Lock)
        {
            template = createRequestId.Length == 0 ? null : ById.Values.FirstOrDefault(candidate => candidate.CreateRequestId == createRequestId)?.Clone();
            return template is not null;
        }
    }

    /// <summary>All templates ordered by name, regardless of the case (07 §2.2).</summary>
    public List<WorkstationTemplateRecord> GetAll()
    {
        lock (Lock)
        {
            return ById.Values
                .OrderBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(template => template.Id)
                .Select(template => template.Clone())
                .ToList();
        }
    }

    /// <summary>The current name of a template; null when there is no such template (any more).</summary>
    public string? GetName(Guid id)
    {
        lock (Lock)
        {
            return ById.TryGetValue(id, out var template) ? template.Name : null;
        }
    }
}
