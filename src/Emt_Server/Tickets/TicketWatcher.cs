using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.MOD.Emt.Emt.Domain;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Tickets;

/// <summary>A ticket and the error it points to (the ticketing module stores the error id as the reference of the ticket).</summary>
public readonly record struct TicketReference(Guid ErrorId, TicketSnapshot Ticket);

/// <summary>Where the tickets come from; the ILP states of the ticketing module in the module, a list in the tests.</summary>
public interface ITicketSource
{
    /// <summary>Reads all tickets that point to an error. False when the ticketing module has not created its states (it is not installed, or not started yet).</summary>
    bool TryReadTickets(out List<TicketReference> tickets);
}

/// <summary>
/// Keeps the errors equal to their tickets (docs/TICKETING-INTEGRATION-PLAN.md, 4.2): a ticket that points to an error is applied to the error whenever it
/// changes. There is no callback from the ticketing module, EMT reads its ILP states. An ILP subscription is called on the main thread of the ILP client,
/// which must never wait for ILP (a change request from there never returns), so the callback only schedules the work on the thread pool; changes that
/// come close together are read once. A slow loop is the safety net: it finds a ticketing module that starts later than EMT and a missed change.
/// An archived ticket vanishes from ILP: that is never treated as a deletion, the error keeps what it knows.
/// </summary>
public sealed class TicketWatcher
{
    private const string LOG_PREFIX = $"[{nameof(TicketWatcher)}]";
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SafetyInterval = TimeSpan.FromSeconds(30);

    private readonly ITicketSource Source;
    private readonly Func<Guid, TicketSnapshot, bool> Apply;
    private readonly CancellationToken StoppingToken;
    private readonly object SyncLock = new();
    private int Pending;
    private bool Available;

    /// <param name="apply">error id, ticket → true when the error changed (<see cref="Errors.ErrorService.ApplyTicket"/>).</param>
    public TicketWatcher(ITicketSource source, Func<Guid, TicketSnapshot, bool> apply, CancellationToken stoppingToken)
    {
        Source = source;
        Apply = apply;
        StoppingToken = stoppingToken;
    }

    /// <summary>Reads the tickets now and applies them to their errors; returns how many errors changed.</summary>
    public int Sync()
    {
        lock (SyncLock)
        {
            if (!Source.TryReadTickets(out var tickets))
            {
                if (Available)
                {
                    Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The tickets are not readable any more, the errors keep what they know");
                }

                Available = false;
                return 0;
            }

            if (!Available)
            {
                Logging.Log(LogLevel.Info, $"{LOG_PREFIX} The ticketing module is available, {tickets.Count} ticket(s) point to errors");
                Available = true;
            }

            var changed = 0;
            foreach (var reference in tickets)
            {
                try
                {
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

            return changed;
        }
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
