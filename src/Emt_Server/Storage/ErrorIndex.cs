using FSDEV.MOD.Emt.Emt.Domain;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Storage;

/// <summary>
/// In-memory copy of all errors within the retention time. Source for the error list table, "my errors", idempotency
/// (ClientRequestId) and the used-check of the catalog. All reads return copies, so callers cannot change the index by accident.
/// </summary>
public class ErrorIndex
{
    private readonly object Lock = new();
    private readonly Dictionary<Guid, ErrorRecord> ErrorsById = new();
    private readonly Dictionary<Guid, Guid> ErrorIdByClientRequestId = new();

    public void Load(IEnumerable<ErrorRecord> records)
    {
        lock (Lock)
        {
            ErrorsById.Clear();
            ErrorIdByClientRequestId.Clear();
            foreach (var record in records)
            {
                AddInternal(record);
            }
        }
    }

    public void Set(ErrorRecord record)
    {
        lock (Lock)
        {
            AddInternal(record);
        }
    }

    public bool Remove(Guid errorId)
    {
        lock (Lock)
        {
            if (!ErrorsById.Remove(errorId, out var removed))
            {
                return false;
            }

            _ = ErrorIdByClientRequestId.Remove(removed.ClientRequestId);
            return true;
        }
    }

    public bool TryGet(Guid errorId, [NotNullWhen(true)] out ErrorRecord? record)
    {
        lock (Lock)
        {
            record = ErrorsById.TryGetValue(errorId, out var found) ? found.Clone() : null;
            return record is not null;
        }
    }

    public bool TryGetByClientRequestId(Guid clientRequestId, [NotNullWhen(true)] out ErrorRecord? record)
    {
        lock (Lock)
        {
            record = null;
            return ErrorIdByClientRequestId.TryGetValue(clientRequestId, out var errorId) && TryGet(errorId, out record);
        }
    }

    public List<ErrorRecord> GetAll()
    {
        lock (Lock)
        {
            return ErrorsById.Values.Select(e => e.Clone()).ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (Lock)
            {
                return ErrorsById.Count;
            }
        }
    }

    public long HighestNumber
    {
        get
        {
            lock (Lock)
            {
                return ErrorsById.Count == 0 ? 0 : ErrorsById.Values.Max(e => e.Number);
            }
        }
    }

    public bool IsCodeUsed(Guid errorCodeId)
    {
        lock (Lock)
        {
            return ErrorsById.Values.Any(e => e.ErrorCodeId == errorCodeId);
        }
    }

    /// <summary>The errors reported by the user that are still relevant and not dismissed by the user: active, or ended since at most <paramref name="recentDays"/> days (07 funcGetMyErrors).</summary>
    public List<ErrorRecord> GetOfReporter(Guid userId, long nowMs, int recentDays, int maxCount)
    {
        var cutoff = nowMs - (recentDays * 24L * 60 * 60 * 1000);
        lock (Lock)
        {
            return ErrorsById.Values
                .Where(e => e.ReporterUserId == userId && e.ReporterDismissedAt == 0 && (!ErrorLifecycle.IsEnded(e.Status) || e.GetEndedAt() >= cutoff))
                .OrderBy(e => ErrorLifecycle.IsActive(e.Status) ? 0 : 1)
                .ThenByDescending(e => e.ReportedAt)
                .Take(maxCount)
                .Select(e => e.Clone())
                .ToList();
        }
    }

    /// <summary>The errors that point to a ticket and are not ended yet: the candidates for "the ticket is gone" (an error that ended, because its ticket was done or gone or by a person, is not looked at any more).</summary>
    public List<ErrorRecord> GetLinkedToTickets()
    {
        lock (Lock)
        {
            return ErrorsById.Values
                .Where(e => e.TicketGuid is not null && ErrorLifecycle.IsActive(e.Status))
                .Select(e => e.Clone())
                .ToList();
        }
    }

    /// <summary>The errors that are linked to the ticket (normally one).</summary>
    public List<ErrorRecord> GetByTicket(Guid ticketGuid)
    {
        lock (Lock)
        {
            return ErrorsById.Values.Where(e => e.TicketGuid == ticketGuid).Select(e => e.Clone()).ToList();
        }
    }

    /// <summary>
    /// The same error (type and workstation; without a workstation: type and reporter) was reported again after this one ended. It counts also when it ended meanwhile, so an old error
    /// does not come back late.
    /// </summary>
    public bool WasReportedAgain(ErrorRecord ended)
    {
        var endedAt = ended.GetEndedAt();
        lock (Lock)
        {
            return ErrorsById.Values.Any(e => e.Id != ended.Id && e.ErrorCodeId == ended.ErrorCodeId && e.WorkstationId == ended.WorkstationId
                && (e.WorkstationId is not null || e.ReporterUserId == ended.ReporterUserId) && e.ReportedAt >= endedAt);
        }
    }

    private void AddInternal(ErrorRecord record)
    {
        var copy = record.Clone();
        ErrorsById[copy.Id] = copy;
        ErrorIdByClientRequestId[copy.ClientRequestId] = copy.Id;
    }
}
