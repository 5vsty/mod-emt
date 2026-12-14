using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Tickets;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// FEATURE-2026-003 / 007: archived tickets are applied, and an error whose ticket is gone from the ticketing module (it deletes archived tickets) is resolved. Since FEATURE-2026-007
/// the status of the error does not follow the ticket on the way (no NEW -> ACKNOWLEDGED -> IN_PROGRESS); only Done and gone resolve it.
/// </summary>
[TestClass]
public class TicketGoneTests
{
    private static readonly Guid TicketGuid = Guid.Parse("c0000000-0000-0000-0000-000000000001");

    private static TicketSnapshot Ticket(string status, Guid? assignee = null, bool archived = false, Guid? guid = null)
    {
        return new TicketSnapshot(guid ?? TicketGuid, "TI00000001", status, assignee, archived);
    }

    private static TicketWatcher Watcher(TestEnvironment env, FakeSource source, TimeSpan? span = null, Func<DateTimeOffset>? now = null)
    {
        return new TicketWatcher(
            source,
            env.Errors.ApplyTicket,
            CancellationToken.None,
            () => env.Index.GetLinkedToTickets().Select(e => new LinkedTicket(e.Id, e.TicketGuid!.Value, e.TicketNumber)).ToList(),
            env.Errors.ApplyTicketGone,
            now,
            span ?? TimeSpan.Zero,
            _ => { });
    }

    private static (TestEnvironment Env, ErrorRecord Error, FakeSource Source, TicketWatcher Watcher) LinkedInProgress()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        source.Tickets.Clear();
        return (env, error, source, watcher);
    }

    [TestMethod]
    [DataRow(TicketStatuses.OPEN, ErrorStatus.New)]
    [DataRow(TicketStatuses.IN_PROGRESS, ErrorStatus.New)]
    [DataRow(TicketStatuses.DONE, ErrorStatus.Resolved)]
    [DataRow("Unknown", ErrorStatus.New)]
    public void UT_TCK_01_Only_a_done_ticket_changes_the_status_of_the_error(string ticketStatus, ErrorStatus expected)
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        _ = env.Errors.ApplyTicket(error.Id, Ticket(ticketStatus, TestEnvironment.Ben));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(expected, stored.Status);
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
    }

    [TestMethod]
    public void UT_TCK_02_An_archived_done_ticket_resolves_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben, archived: true)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
        Assert.AreEqual("TI00000001", stored.TicketNumber);
    }

    [TestMethod]
    public void UT_TCK_03_An_archived_ticket_that_is_not_done_does_not_resolve_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben, archived: true));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);
    }

    [TestMethod]
    public void UT_TCK_04_A_ticket_gone_once_changes_nothing()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        Assert.IsTrue(env.Index.TryGet(error.Id, out var before));

        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(before.Version, after.Version);
        Assert.AreEqual(ErrorStatus.New, after.Status);
    }

    [TestMethod]
    public void UT_TCK_05_A_ticket_gone_twice_resolves_the_error_and_the_status_change_is_the_last_event()
    {
        var (env, error, _, watcher) = LinkedInProgress();

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(1, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
        Assert.IsTrue(stored.FinalizedAt > 0, "RESOLVED is an end state");
        Assert.AreEqual(TicketGuid, stored.TicketGuid, "the link stays, for the history");
        var removed = stored.Events.Single(e => e.EventType == ErrorEventTypes.TICKET_REMOVED);
        Assert.AreEqual(ErrorService.TICKETING_ACTOR_NAME, removed.UserName);
        Assert.AreEqual(Guid.Empty, removed.UserId);
        Assert.AreEqual("TI00000001", removed.Text);
        var last = stored.Events.Last();
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, last.EventType);
        Assert.AreEqual("NEW", last.FromValue);
        Assert.AreEqual("RESOLVED", last.ToValue);
        Assert.IsTrue(stored.Events.ToList().IndexOf(removed) < stored.Events.ToList().IndexOf(last));
        var (changed, type) = env.Observer.Changes.Last();
        Assert.AreEqual(ErrorChangeType.Updated, type);
        Assert.AreEqual(ErrorStatus.Resolved, changed.Status, "observers are told");
        Assert.AreEqual(stored.Version, env.Store.Records[error.Id].Version, "written to the store");
    }

    [TestMethod]
    public void UT_TCK_06_A_ticket_gone_while_the_error_is_ended_unknown_or_already_gone_changes_nothing()
    {
        var env = new TestEnvironment();
        var gone = env.Submit();
        var cancelled = env.Submit(TestEnvironment.Chris);
        _ = env.Errors.ApplyTicket(gone.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Errors.ApplyTicketGone(gone.Id, TicketGuid, "TI00000001"));
        Assert.IsFalse(env.Errors.ApplyTicketGone(gone.Id, TicketGuid, "TI00000001"), "already gone (the error is resolved)");
        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Chris, cancelled.Id, cancelled.Version, "reported by mistake").Successful);
        Assert.IsFalse(env.Errors.ApplyTicketGone(cancelled.Id, TicketGuid, "TI00000001"), "cancelled");
        Assert.IsFalse(env.Errors.ApplyTicketGone(Guid.NewGuid(), TicketGuid, "TI00000001"), "unknown");
    }

    [TestMethod]
    public void UT_TCK_06b_A_removal_of_another_ticket_changes_nothing()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var before));

        Assert.IsFalse(env.Errors.ApplyTicketGone(error.Id, Guid.NewGuid(), "TI00000009"));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(before.Version, after.Version);
        Assert.AreEqual(before.Events.Count, after.Events.Count);
        Assert.AreEqual(ErrorStatus.New, after.Status);
    }

    [TestMethod]
    public void UT_TCK_10_An_error_that_was_resolved_because_its_ticket_is_gone_is_not_looked_at_again()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        _ = watcher.Sync();
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(0, env.Index.GetLinkedToTickets().Count, "an ended error is no candidate for 'gone' any more");

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.Resolved, after.Status);
        Assert.AreEqual(resolved.Version, after.Version);
        Assert.AreEqual(resolved.Events.Count, after.Events.Count);
        Assert.AreEqual(TicketGuid, after.TicketGuid, "the link stays, for the history");
    }

    [TestMethod]
    public void UT_TCK_11_A_new_ticket_does_not_take_over_an_error_that_was_resolved_because_its_old_ticket_is_gone()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        _ = watcher.Sync();
        Assert.AreEqual(1, watcher.Sync());
        var newGuid = Guid.Parse("c0000000-0000-0000-0000-000000000002");

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, new TicketSnapshot(newGuid, "TI00000002", TicketStatuses.OPEN, null, false)), "AC-08: the error is ended, the operator reports again");

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
    }

    [TestMethod]
    public void UT_TCK_12_A_ticket_that_is_there_but_not_parsable_does_not_resolve_the_error()
    {
        var (env, error, source, watcher) = LinkedInProgress();
        source.Extra.Add(TicketGuid);

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);
    }

    [TestMethod]
    public void UT_TCK_13_The_misses_must_also_span_the_minimum_time()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        var time = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var watcher = Watcher(env, source, TimeSpan.FromSeconds(30), () => time);
        Assert.AreEqual(1, watcher.Sync());
        source.Tickets.Clear();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        time += TimeSpan.FromSeconds(1);
        Assert.AreEqual(0, watcher.Sync(), "second miss, but only a second later");
        time += TimeSpan.FromSeconds(10);
        Assert.AreEqual(0, watcher.Sync(), "third miss, still too early");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var early));
        Assert.AreEqual(ErrorStatus.New, early.Status);

        time += TimeSpan.FromSeconds(20);
        Assert.AreEqual(1, watcher.Sync(), "the misses span the interval");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    [TestMethod]
    public void UT_TCK_14_Active_errors_of_the_reporter_are_never_pushed_out_by_resolved_ones()
    {
        var env = new TestEnvironment();
        var open = env.Submit();
        env.Clock.UtcNowMs += 1000;
        var resolvedA = env.Submit();
        env.Clock.UtcNowMs += 1000;
        var resolvedB = env.Submit();
        _ = env.Errors.ApplyTicket(resolvedA.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben, guid: Guid.NewGuid()));
        _ = env.Errors.ApplyTicket(resolvedB.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben, guid: Guid.NewGuid()));

        var shown = env.Index.GetOfReporter(TestEnvironment.Anna, env.Clock.UtcNowMs, 7, 2);

        Assert.AreEqual(2, shown.Count);
        Assert.AreEqual(open.Id, shown[0].Id, "the active error comes first");
        Assert.AreEqual(resolvedB.Id, shown[1].Id, "then the newest of the others");
    }

    [TestMethod]
    public void UT_TCK_07_A_source_that_is_not_readable_changes_nothing_and_does_not_count()
    {
        var (env, error, source, watcher) = LinkedInProgress();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        source.Available = false;
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);

        // what was counted before the failed reads is forgotten, and the first read after them looks for nothing
        source.Available = true;
        Assert.AreEqual(0, watcher.Sync(), "first read after the failure");
        Assert.AreEqual(0, watcher.Sync(), "first miss");
        Assert.AreEqual(1, watcher.Sync(), "second miss");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    [TestMethod]
    public void UT_TCK_15_After_failed_reads_the_first_good_read_skips_and_the_misses_must_span_the_time()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        var time = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var watcher = Watcher(env, source, TimeSpan.FromSeconds(10), () => time);
        Assert.AreEqual(1, watcher.Sync());
        source.Tickets.Clear();
        Assert.AreEqual(0, watcher.Sync(), "partial read: miss 1");
        time += TimeSpan.FromSeconds(60);
        source.Available = false;
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        source.Available = true;

        Assert.AreEqual(0, watcher.Sync(), "first good read after the failure: nothing");
        time += TimeSpan.FromSeconds(1);
        Assert.AreEqual(0, watcher.Sync(), "first miss counted from here");
        time += TimeSpan.FromSeconds(11);
        Assert.AreEqual(1, watcher.Sync(), "two reads that span the minimum time");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    [TestMethod]
    public void UT_TCK_16_The_first_miss_schedules_one_extra_read_after_the_minimum_span()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        var time = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        var watcher = new TicketWatcher(
            source,
            env.Errors.ApplyTicket,
            CancellationToken.None,
            () => env.Index.GetLinkedToTickets().Select(e => new LinkedTicket(e.Id, e.TicketGuid!.Value, e.TicketNumber)).ToList(),
            env.Errors.ApplyTicketGone,
            () => time,
            null,
            delays.Add);
        Assert.AreEqual(1, watcher.Sync());
        source.Tickets.Clear();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(11) }, delays);
        Assert.AreEqual(0, watcher.Sync(), "second miss, no new schedule");
        Assert.AreEqual(1, delays.Count);

        time += TimeSpan.FromSeconds(11);
        Assert.AreEqual(1, watcher.Sync(), "the extra read resolves it");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    [TestMethod]
    public void UT_TCK_17_A_ticket_that_is_done_resolves_once_and_is_not_applied_again_when_it_stays_or_is_opened_again()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        // AC-14: Done -> Open -> InProgress -> Done: the error stays as it is, nothing is written
        foreach (var status in new[] { TicketStatuses.OPEN, TicketStatuses.IN_PROGRESS, TicketStatuses.DONE })
        {
            source.Tickets[0] = new TicketReference(error.Id, Ticket(status, TestEnvironment.Ben));
            Assert.AreEqual(0, watcher.Sync(), status);
        }

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.Resolved, after.Status);
        Assert.AreEqual(resolved.Version, after.Version);
        Assert.AreEqual(resolved.Events.Count, after.Events.Count);
    }

    [TestMethod]
    public void UT_TCK_19_A_resolved_error_whose_ticket_is_archived_afterwards_stays_as_it_is()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        source.Tickets.Clear();

        Assert.AreEqual(0, watcher.Sync(), "first miss: the error is ended, there is nothing to look for");
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
        Assert.AreEqual(resolved.Version, stored.Version);
        Assert.AreEqual(1, stored.Events.Count(e => e.EventType == ErrorEventTypes.STATUS_CHANGED), "only the change to resolved by the Done ticket");
        Assert.AreEqual(0, stored.Events.Count(e => e.EventType == ErrorEventTypes.TICKET_REMOVED));
    }

    [TestMethod]
    public void UT_TCK_20_A_second_ticket_waits_while_the_linked_one_is_missing_and_does_not_take_the_error_once_it_is_resolved_by_the_missing_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var otherGuid = Guid.Parse("c0000000-0000-0000-0000-000000000002");
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());

        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben, guid: otherGuid)));
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
        Assert.AreEqual(ErrorStatus.New, stored.Status);

        // the linked ticket is missing once: the other one still waits
        source.Tickets.RemoveAt(0);
        Assert.AreEqual(0, watcher.Sync(), "first miss");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var waiting));
        Assert.AreEqual(TicketGuid, waiting.TicketGuid);

        // the linked ticket is gone: the error is resolved (ended), the other ticket changes nothing
        Assert.AreEqual(1, watcher.Sync(), "second miss: the error is resolved");
        Assert.AreEqual(0, watcher.Sync(), "the other ticket does not take an ended error");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(TicketGuid, after.TicketGuid);
        Assert.AreEqual(ErrorStatus.Resolved, after.Status);
    }

    [TestMethod]
    public void UT_TCK_08_The_same_sync_again_adds_no_events()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        _ = watcher.Sync();
        _ = watcher.Sync();
        Assert.IsTrue(env.Index.TryGet(error.Id, out var before));
        var changes = env.Observer.Changes.Count;

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(before.Version, after.Version);
        Assert.AreEqual(before.Events.Count, after.Events.Count);
        Assert.AreEqual(changes, env.Observer.Changes.Count, "nobody is told twice");
    }

    [TestMethod]
    public void UT_TCK_09_A_ticket_that_is_seen_again_after_one_miss_starts_the_count_again()
    {
        var (env, error, source, watcher) = LinkedInProgress();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        Assert.AreEqual(0, watcher.Sync(), "seen again");
        source.Tickets.Clear();
        Assert.AreEqual(0, watcher.Sync(), "first miss again, not the second");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);

        Assert.AreEqual(1, watcher.Sync(), "second miss in a row");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    private sealed class FakeSource : ITicketSource
    {
        public bool Available { get; set; } = true;

        public List<TicketReference> Tickets { get; } = [];

        public List<Guid> Extra { get; } = [];

        public bool TryReadTickets(out List<TicketReference> tickets, out HashSet<Guid> presentGuids)
        {
            tickets = [.. Tickets];
            presentGuids = Tickets.Select(t => t.Ticket.TicketGuid).Concat(Extra).ToHashSet();
            return Available;
        }
    }
}
