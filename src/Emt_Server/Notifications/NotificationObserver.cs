using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using System.Threading.Channels;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>
/// Creates the notification of a new error for each error manager (FR-24, FR-27, FEATURE-2026-007 FR-B2) and moves all notifications of an error to the history when the
/// error ends (resolved, cancelled, closed, rejected; FR-B3). A notification stays active until then, also after its recipient has read it (no "OK" button). The work runs
/// one job at a time on its own thread, in the order of the changes, so a slow or missing Notifications module never delays a report and a failure never undoes a change (NFR-07).
/// </summary>
public class NotificationObserver : IErrorObserver
{
    private const string LOG_PREFIX = $"[{nameof(NotificationObserver)}]";
    private const char SEPARATOR = ';';

    /// <summary>How many failed sends one pass of <see cref="ResendMissing"/> tolerates before it gives up until the next pass (a Notifications module that is down is not asked for every manager of every error).</summary>
    internal const int MaxFailuresPerResend = 5;

    private readonly INotificationPublisher Publisher;
    private readonly INotificationStateStore Store;
    private readonly Func<Guid, string, bool> HasPermission;
    private readonly Func<IReadOnlyCollection<Guid>> GetManagers;
    private readonly Func<ErrorRecord, string> GetTicketStatus;
    private readonly Channel<Action>? Queue;

    /// <param name="runInline">true = run each job at once on the calling thread (tests).</param>
    /// <param name="getTicketStatus">error → the status of its ticket as the ticketing module has it now (Open, InProgress, Done); null = no ticketing, always empty.</param>
    public NotificationObserver(INotificationPublisher publisher, INotificationStateStore store, Func<Guid, string, bool> hasPermission, Func<IReadOnlyCollection<Guid>> getManagers, CancellationToken stoppingToken, bool runInline = false, Func<ErrorRecord, string>? getTicketStatus = null)
    {
        Publisher = publisher;
        Store = store;
        HasPermission = hasPermission;
        GetManagers = getManagers;
        GetTicketStatus = getTicketStatus ?? (_ => string.Empty);

        if (!runInline)
        {
            Queue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
            _ = Task.Run(() => RunAsync(stoppingToken), CancellationToken.None);
        }
    }

    public void OnErrorChanged(ErrorRecord error, ErrorChangeType changeType)
    {
        try
        {
            var snapshot = error.Clone();
            var ticketStatus = GetTicketStatus(snapshot);
            var messages = NotificationRecipients.Resolve(snapshot, changeType, HasPermission, GetManagers).Select(message => message with { TicketStatus = ticketStatus }).ToList();
            var archiveAll = changeType == ErrorChangeType.Updated && ErrorLifecycle.IsEnded(snapshot.Status);

            // what became of the error or of its ticket is carried to its notifications (N-02); an error that ended is written by ArchiveAll, right before it is archived
            var update = changeType is ErrorChangeType.Updated or ErrorChangeType.Refreshed && !archiveAll;
            if (messages.Count == 0 && !archiveAll && !update)
            {
                return;
            }

            var actorName = changeType == ErrorChangeType.Created ? snapshot.ReporterName : snapshot.Events[^1].UserName;
            Enqueue(() =>
            {
                // the error ended: all its notifications go to the history
                if (archiveAll)
                {
                    ArchiveAll(snapshot.Id);
                }
                else if (update)
                {
                    UpdateFields(snapshot.Id, NotificationFields.Of(snapshot, ticketStatus));
                }

                _ = Publish(snapshot, actorName, messages, false);
            });
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The notifications of error {error.ErrorNumber} could not be created");
        }
    }

    /// <summary>
    /// FEATURE-2026-010 N-03: every error that has not ended gets a notification for every manager who has none for it: a send that failed (the Notifications module was down), a manager who was
    /// authorised after the error was reported, an error that was reported before the notifications existed. Never for the reporter of the error, never a second one for a manager who has one.
    /// Called when the module is reachable at the start and then every 5 minutes. The work runs in the order of the other jobs, one at a time, and every send checks again who has a notification,
    /// so a pass that overlaps another pass or the normal send of a new error sends nothing twice.
    /// A manager who has no notification for an open error gets one: this module has no way for a user to dismiss or archive a notification (the buttons are Open and Create ticket, which keep it,
    /// FEATURE-2026-007 FR-B2), so a missing notification is never a decision of the manager. What an administrator deletes from ILP is sent again once; a dismissal feature would need to be remembered here.
    /// </summary>
    public void ResendMissing()
    {
        try
        {
            Enqueue(ResendMissingNow);
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The resend of the missing notifications failed");
        }
    }

    private void ResendMissingNow()
    {
        var managers = GetManagers().Distinct().ToList();
        if (managers.Count == 0)
        {
            return;
        }

        var failures = 0;
        foreach (var errorId in Store.GetActive())
        {
            if (failures >= MaxFailuresPerResend)
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} {failures} notifications could not be sent, the rest is tried in the next pass");
                return;
            }

            if (!Store.TryGet(errorId, out var error) || ErrorLifecycle.IsEnded(error.Status))
            {
                continue;
            }

            var ticketStatus = GetTicketStatus(error);
            var messages = managers.Where(user => user != error.ReporterUserId).Select(user => new NotificationMessage(user, NotificationKinds.NEW_ERROR, string.Empty, ticketStatus)).ToList();
            failures += Publish(error, error.ReporterName, messages, true);
        }
    }


    /// <summary>
    /// Archives the notifications of every ended error that still has active ones: those whose archiving failed (the Notifications module was down when the error ended) and
    /// those of errors that ended before this version. Called when the module is reachable at the start and then regularly; the work runs in the order of the other jobs.
    /// </summary>
    public void SweepEnded()
    {
        try
        {
            Enqueue(() =>
            {
                foreach (var errorId in Store.GetEndedWithNotifications())
                {
                    ArchiveAll(errorId);
                }
            });
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The sweep of the notifications of ended errors failed");
        }
    }

    private void Enqueue(Action job)
    {
        if (Queue is null)
        {
            RunJob(job);
            return;
        }

        _ = Queue.Writer.TryWrite(job);
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in Queue!.Reader.ReadAllAsync(stoppingToken))
            {
                RunJob(job);
            }
        }
        catch (OperationCanceledException)
        {
            Logging.Log(LogLevel.Debug, $"{LOG_PREFIX} Stopped");
        }
    }

    private static void RunJob(Action job)
    {
        try
        {
            job();
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} A notification job failed");
        }
    }

    private static List<string> Parse(string notificationIds) => notificationIds.Split(SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>The users who have an active notification of the error (read from the notifications themselves, a notification that is not active any more does not count).</summary>
    private HashSet<Guid> GetCovered(ErrorRecord error)
    {
        var covered = new HashSet<Guid>();
        foreach (var id in Parse(error.NotificationId))
        {
            if (Publisher.TryGetRecipient(id, out var recipient))
            {
                _ = covered.Add(recipient);
            }
        }

        return covered;
    }

    /// <summary>
    /// Creates the notifications of the messages that are still missing: a user who already has an active notification of the error gets none (the send of a new error and a pass of
    /// <see cref="ResendMissing"/> can both see the same error). <paramref name="stopAtFirstFailure"/>: a pass of the resend does not try the other users of an error after a failed send.
    /// </summary>
    /// <returns>The number of sends that failed.</returns>
    private int Publish(ErrorRecord snapshot, string actorName, List<NotificationMessage> messages, bool stopAtFirstFailure)
    {
        if (messages.Count == 0 || !Store.TryGet(snapshot.Id, out var before))
        {
            return 0;
        }

        var covered = GetCovered(before);
        var missing = messages.Where(message => !covered.Contains(message.UserId)).GroupBy(message => message.UserId).Select(group => group.First()).ToList();
        if (missing.Count == 0)
        {
            return 0;
        }

        var created = new List<string>();
        var failed = 0;
        foreach (var message in missing)
        {
            if (Publisher.TryPublish(snapshot, message, actorName, out var notificationId))
            {
                created.Add(notificationId);
            }
            else
            {
                failed++;
                if (stopAtFirstFailure)
                {
                    break;
                }
            }
        }

        if (failed > 0)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} {failed} of {missing.Count} notifications of error {snapshot.ErrorNumber} were not created");
        }

        if (!Store.TryGet(snapshot.Id, out var current))
        {
            return failed;
        }

        var all = Parse(current.NotificationId);
        all.AddRange(created);
        var state = all.Count > 0 ? ErrorRecord.NOTIFICATION_ACTIVE : failed > 0 ? ErrorRecord.NOTIFICATION_FAILED : current.NotificationState;
        _ = Store.TrySetNotification(snapshot.Id, string.Join(SEPARATOR, all), state);
        return failed;
    }

    /// <summary>Writes the status of the error and of its ticket into every active notification of the error; a notification that is not active any more is skipped. Writes nothing that did not change (the Notifications client checks).</summary>
    private void UpdateFields(Guid errorId, NotificationFields fields)
    {
        if (!Store.TryGet(errorId, out var error))
        {
            return;
        }

        foreach (var id in Parse(error.NotificationId))
        {
            _ = Publisher.TryUpdateFields(id, fields);
        }
    }

    private void ArchiveAll(Guid errorId)
    {
        if (!Store.TryGet(errorId, out var error))
        {
            return;
        }

        var ids = Parse(error.NotificationId);
        if (ids.Count == 0)
        {
            return;
        }

        // the history keeps what the notifications say when they are archived: the end result of the error and of its ticket
        UpdateFields(errorId, NotificationFields.Of(error, GetTicketStatus(error)));

        // one that cannot be moved now stays in the list and is tried again with the next change
        var remaining = ids.Where(id => !Publisher.TryArchive(id)).ToList();
        if (remaining.Count > 0)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} {remaining.Count} notifications of error {error.ErrorNumber} were not archived, they stay active");
        }

        _ = Store.TrySetNotification(errorId, string.Join(SEPARATOR, remaining), remaining.Count == 0 ? ErrorRecord.NOTIFICATION_ARCHIVED : ErrorRecord.NOTIFICATION_ACTIVE);
    }
}
