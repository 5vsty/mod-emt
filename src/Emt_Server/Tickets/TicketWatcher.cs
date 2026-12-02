using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.MOD.Emt.Emt.Domain;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Tickets;

/// <summary>A ticket and the error it points to (the ticketing module stores the error id as the reference of the ticket).</summary>
public readonly record struct TicketReference(Guid ErrorId, TicketSnapshot Ticket);

/// <summary>An error that points to a ticket.</summary>
public readonly record struct LinkedTicket(Guid ErrorId, Guid TicketGuid, string TicketNumber);

/// <summary>Where the tickets come from; the ILP states of the ticketing module in the module, a list in the tests.</summary>
public interface ITicketSource
{
    /// <summary>Reads all tickets that point to an error; <paramref name="presentGuids"/> holds the guid of EVERY ticket that is there, parsable or not. False when the ticketing module has not created its states (it is not installed, or not started yet).</summary>
    bool TryReadTickets(out List<TicketReference> tickets, out HashSet<Guid> presentGuids);
}

/// <summary>
/// Keeps the errors equal to their tickets (docs/TICKETING-INTEGRATION-PLAN.md, 4.2): a ticket that points to an error is applied to the error whenever it
/// changes. There is no callback from the ticketing module, EMT reads its ILP states. An ILP subscription is called on the main thread of the ILP client,
/// which must never wait for ILP (a change request from there never returns), so the callback only schedules the work on the thread pool; changes that
/// come close together are read once. A slow loop is the safety net: it finds a ticketing module that starts later than EMT and a missed change.
/// The ticketing module deletes a ticket from ILP when it archives it: a ticket that
/// is missing in <see cref="MissesBeforeGone"/> successful reads in a row, over at least ten seconds, is gone (an extra read follows the first miss), and its error is resolved. A read that fails is no read: it never counts.
/// Latency of "gone": with the subscription about MinMissSpan + 1 s after the ticket vanished; without it up to the safety interval + MinMissSpan + 1 s.
/// </summary>
public sealed class TicketWatcher
{
    private const string LOG_PREFIX = $"[{nameof(TicketWatcher)}]";
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SafetyInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultMissSpan = TimeSpan.FromSeconds(10);

    /// <summary>How many successful reads in a row must miss the ticket of an error before the ticket counts as gone.</summary>
    public const int MissesBeforeGone = 2;

    private readonly ITicketSource Source;
    private readonly Func<Guid, TicketSnapshot, bool> Apply;
    private readonly Func<List<LinkedTicket>>? GetLinked;
    private readonly Func<Guid, Guid, string, bool>? ApplyGone;
    private readonly CancellationToken StoppingToken;
    private readonly object SyncLock = new();
    private readonly Action<TimeSpan>? ScheduleExtra;
    private readonly Func<DateTimeOffset> Now;
    private readonly TimeSpan MinMissSpan;
    private readonly Dictionary<Guid, (int Count, DateTimeOffset First)> Misses = [];
    private int Pending;
    private bool Available;

    /// <param name="apply">error id, ticket → true when the error changed (<see cref="Errors.ErrorService.ApplyTicket"/>).</param>
    /// <param name="getLinked">the errors that point to a ticket and are not final and whose ticket is not gone yet; null = a missing ticket is never looked for.</param>
    /// <param name="applyGone">error id, ticket guid, ticket number → true when the error changed (<see cref="Errors.ErrorService.ApplyTicketGone"/>).</param>
    /// <param name="now">the clock (UTC); a test sets it.</param>
    /// <param name="minMissSpan">how long a ticket must have been missing, from the first miss, before it counts as gone; default 10 seconds.</param>
    /// <param name="scheduleExtraSync">a test replaces the extra read that follows the first miss of an error (delay → nothing).</param>
    public TicketWatcher(ITicketSource source, Func<Guid, TicketSnapshot, bool> apply, CancellationToken stoppingToken, Func<List<LinkedTicket>>? getLinked = null, Func<Guid, Guid, string, bool>? applyGone = null, Func<DateTimeOffset>? now = null, TimeSpan? minMissSpan = null, Action<TimeSpan>? scheduleExtraSync = null)
    {
        ScheduleExtra = scheduleExtraSync;
        Source = source;
        Apply = apply;
        StoppingToken = stoppingToken;
        GetLinked = getLinked;
        ApplyGone = applyGone;
        Now = now ?? (() => DateTimeOffset.UtcNow);
        MinMissSpan = minMissSpan ?? DefaultMissSpan;
    }

    /// <summary>Reads the tickets now and applies them to their errors; returns how many errors changed.</summary>
    public int Sync()
    {
        lock (SyncLock)
        {
            if (!Source.TryReadTickets(out var tickets, out var presentGuids))
            {
                if (Available)
                {
                    Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The tickets are not readable any more, the errors keep what they know");
                }

                // a read that fails is no read: what was counted so far is forgotten
                Available = false;
                Misses.Clear();
                return 0;
            }

            // the first read after a failed one (or after the start) never looks for missing tickets: the ticketing module may just have started with empty states
            var skipGone = !Available;
            if (!Available)
            {
                Logging.Log(LogLevel.Info, $"{LOG_PREFIX} The ticketing module is available, {tickets.Count} ticket(s) point to errors");
                Available = true;
            }

            var linkedGuids = new Dictionary<Guid, Guid>();
            if (GetLinked is not null)
            {
                try
                {
                    foreach (var linked in GetLinked())
                    {
                        linkedGuids[linked.ErrorId] = linked.TicketGuid;
                    }
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The linked errors could not be read | {exception}");
                }
            }

            var changed = 0;
            foreach (var reference in tickets)
            {
                // an error follows the ticket it is linked to until that ticket is noted as gone (then the error is no candidate any more, its ticket status is Archived):
                // another ticket that points to it must wait, also while the linked ticket is only missing once
                if (linkedGuids.TryGetValue(reference.ErrorId, out var linkedGuid) && linkedGuid != reference.Ticket.TicketGuid)
                {
                    continue;
                }

                try
                {
                    _ = linkedGuids.TryAdd(reference.ErrorId, reference.Ticket.TicketGuid);
                    if (Apply(reference.ErrorId, reference.Ticket))
                    {
                        changed++;
                    }
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The ticket {reference.Ticket.TicketNumber} could not be applied to error {reference.ErrorId} | {exception}");
                }
            }

            return skipGone ? changed : changed + ApplyGoneTickets(presentGuids);
        }
    }

    /// <summary>Only called after a successful read; <paramref name="seen"/> holds every ticket guid that is there. An error whose ticket was missing in <see cref="MissesBeforeGone"/> reads in a row loses its ticket.</summary>
    private int ApplyGoneTickets(HashSet<Guid> seen)
    {
        if (GetLinked is null || ApplyGone is null)
        {
            return 0;
        }

        var changed = 0;
        try
        {
            var candidates = GetLinked();
            var current = new HashSet<Guid>();
            var firstMiss = false;
            foreach (var linked in candidates)
            {
                if (seen.Contains(linked.TicketGuid))
                {
                    continue;
                }

                _ = current.Add(linked.ErrorId);
                var now = Now();
                var (count, first) = Misses.TryGetValue(linked.ErrorId, out var known) ? known : (0, now);
                if (count == 0)
                {
                    firstMiss = true;
                }

                count++;
                if (count < MissesBeforeGone || now - first < MinMissSpan)
                {
                    Misses[linked.ErrorId] = (count, first);
                    continue;
                }

                _ = Misses.Remove(linked.ErrorId);
                _ = current.Remove(linked.ErrorId);
                try
                {
                    if (ApplyGone(linked.ErrorId, linked.TicketGuid, linked.TicketNumber))
                    {
                        changed++;
                    }
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The removal of the ticket {linked.TicketNumber} could not be applied to error {linked.ErrorId} | {exception}");
                }
            }

            // a ticket that is back (or an error that is no candidate any more) starts again from zero
            foreach (var errorId in Misses.Keys.Where(id => !current.Contains(id)).ToList())
            {
                _ = Misses.Remove(errorId);
            }

            // do not wait for the next safety round: read once more as soon as the misses can span the minimum time
            if (firstMiss)
            {
                ScheduleExtraSync(MinMissSpan + TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The errors of missing tickets could not be checked | {exception}");
        }

        return changed;
    }

    /// <summary>One more read after <paramref name="delay"/>, on the thread pool (never in the ILP callback); the test replaces it.</summary>
    private void ScheduleExtraSync(TimeSpan delay)
    {
        if (ScheduleExtra is not null)
        {
            ScheduleExtra(delay);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, StoppingToken);
                _ = Sync();
            }
            catch (OperationCanceledException)
            {
                // EMT stops
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The extra ticket read failed | {exception}");
            }
        }, CancellationToken.None);
    }

    /// <summary>Starts the subscription (as soon as the states exist) and the safety loop; returns at once.</summary>
    public void Start(IClientController ilp)
    {
        _ = Task.Run(async () =>
        {
            var subscribed = false;
            while (!StoppingToken.IsCancellationRequested)
            {
                try
                {
                    // the ticketing module creates its states when it starts: until then there is nothing to subscribe to
                    if (!subscribed && ilp.TryGetState(Constants.Ilp.Paths.TICKETS, out _))
                    {
                        subscribed = ilp.RegisterSubscription(Constants.Ilp.Paths.TICKETS, _ => Schedule(), true, out _) == ExecutionResponse.SUCCEEDED;
                        if (!subscribed)
                        {
                            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Could not watch the tickets on ILP, they are read every {SafetyInterval.TotalSeconds:0} seconds");
                        }
                    }

                    _ = Sync();
                    await Task.Delay(SafetyInterval, StoppingToken);
                }
                catch (OperationCanceledException)
                {
                    // EMT stops
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The ticket loop failed, it goes on | {exception}");
                    await Task.Delay(SafetyInterval, CancellationToken.None);
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>Called from the subscription: returns at once.</summary>
    public void Schedule()
    {
        if (Interlocked.Exchange(ref Pending, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Debounce, StoppingToken);
                _ = Interlocked.Exchange(ref Pending, 0);
                _ = Sync();
            }
            catch (OperationCanceledException)
            {
                // EMT stops
            }
        }, CancellationToken.None);
    }
}
