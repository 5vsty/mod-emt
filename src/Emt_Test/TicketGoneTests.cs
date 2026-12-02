using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using FSDEV.MOD.Emt.Emt_Server.Tickets;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>FEATURE-2026-003: archived tickets are applied, and an error whose ticket is gone from the ticketing module (it deletes archived tickets) is resolved.</summary>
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
    [DataRow(TicketStatuses.OPEN, false, ErrorStatus.New)]
    [DataRow(TicketStatuses.OPEN, true, ErrorStatus.Acknowledged)]
    [DataRow(TicketStatuses.IN_PROGRESS, true, ErrorStatus.InProgress)]
    [DataRow(TicketStatuses.DONE, true, ErrorStatus.Resolved)]
    [DataRow("Unknown", true, ErrorStatus.New)]
    public void UT_TCK_01_The_error_follows_the_ticket_per_case(string ticketStatus, bool hasAssignee, ErrorStatus expected)
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        _ = env.Errors.ApplyTicket(error.Id, Ticket(ticketStatus, hasAssignee ? TestEnvironment.Ben : null));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(expected, stored.Status);
        Assert.AreEqual(ticketStatus, stored.TicketStatus);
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
    public void UT_TCK_03_The_status_never_goes_back_even_for_an_archived_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben, archived: true));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status);
    }

    [TestMethod]
    public void UT_TCK_04_A_ticket_gone_once_changes_nothing()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        Assert.IsTrue(env.Index.TryGet(error.Id, out var before));

        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(before.Version, after.Version);
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
    }

    [TestMethod]
    public void UT_TCK_05_A_ticket_gone_twice_resolves_the_error_and_the_status_change_is_the_last_event()
    {
        var (env, error, _, watcher) = LinkedInProgress();

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(1, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
        Assert.AreEqual(TicketStatuses.ARCHIVED, stored.TicketStatus);
        Assert.AreEqual(TicketGuid, stored.TicketGuid, "the link stays, for the history");
        var removed = stored.Events.Single(e => e.EventType == ErrorEventTypes.TICKET_REMOVED);
        Assert.AreEqual(ErrorService.TICKETING_ACTOR_NAME, removed.UserName);
        Assert.AreEqual(Guid.Empty, removed.UserId);
        Assert.AreEqual("TI00000001", removed.Text);
        var last = stored.Events.Last();
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, last.EventType);
        Assert.AreEqual("IN_PROGRESS", last.FromValue);
        Assert.AreEqual("RESOLVED", last.ToValue);
        Assert.IsTrue(stored.Events.ToList().IndexOf(removed) < stored.Events.ToList().IndexOf(last));
        var (changed, type) = env.Observer.Changes.Last();
        Assert.AreEqual(ErrorChangeType.Updated, type);
        Assert.AreEqual(ErrorStatus.Resolved, changed.Status, "observers are told");
        Assert.AreEqual(stored.Version, env.Store.Records[error.Id].Version, "written to the store");
    }

    [TestMethod]
    public void UT_TCK_06_A_ticket_gone_while_the_error_is_final_unknown_or_already_gone_changes_nothing()
    {
        var env = new TestEnvironment();
        var gone = env.Submit();
        var closed = env.Submit(TestEnvironment.Chris);
        _ = env.Errors.ApplyTicket(gone.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Errors.ApplyTicketGone(gone.Id, TicketGuid, "TI00000001"));
        Assert.IsFalse(env.Errors.ApplyTicketGone(gone.Id, TicketGuid, "TI00000001"), "already gone");
        _ = env.Errors.ApplyTicket(closed.Id, Ticket(TicketStatuses.OPEN));
        Assert.IsTrue(env.Index.TryGet(closed.Id, out var current));
        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Chris, closed.Id, current.Version, "reported by mistake").Successful);
        Assert.IsFalse(env.Errors.ApplyTicketGone(closed.Id, TicketGuid, "TI00000001"), "final");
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
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
    }

    [TestMethod]
    public void UT_TCK_10_A_reopened_error_whose_ticket_is_gone_is_not_resolved_again()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        _ = watcher.Sync();
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var reopened));
        Assert.AreEqual(ErrorStatus.InProgress, reopened.Status);

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
        Assert.AreEqual(reopened.Version, after.Version);
        Assert.AreEqual(reopened.Events.Count, after.Events.Count);
        Assert.AreEqual(TicketGuid, after.TicketGuid, "the link stays, for the history");
    }

    [TestMethod]
    public void UT_TCK_11_A_new_ticket_still_links_to_an_error_whose_old_ticket_is_gone()
    {
        var (env, error, _, watcher) = LinkedInProgress();
        _ = watcher.Sync();
        Assert.AreEqual(1, watcher.Sync());
        var newGuid = Guid.Parse("c0000000-0000-0000-0000-000000000002");

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, new TicketSnapshot(newGuid, "TI00000002", TicketStatuses.OPEN, null, false)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(newGuid, stored.TicketGuid);
        Assert.AreEqual("TI00000002", stored.TicketNumber);
        Assert.AreEqual(TicketStatuses.OPEN, stored.TicketStatus);
        Assert.AreEqual(1, stored.Events.Count(e => e.EventType == ErrorEventTypes.TICKET_LINKED && e.Text == "TI00000002"));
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
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status);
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
        Assert.AreEqual(ErrorStatus.InProgress, early.Status);

        time += TimeSpan.FromSeconds(20);
        Assert.AreEqual(1, watcher.Sync(), "the misses span the interval");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
    }

    [TestMethod]
    public void UT_TCK_14_Open_errors_of_the_reporter_are_never_pushed_out_by_resolved_ones()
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
        Assert.AreEqual(open.Id, shown[0].Id, "the open error comes first");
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
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status);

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
        TicketWatcher? watcher = null;
        watcher = new TicketWatcher(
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
    public void UT_TCK_17_A_reopened_error_is_not_resolved_again_by_a_done_ticket_that_stays()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var reopened));

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
        Assert.AreEqual(reopened.Version, after.Version);

        // the ticket changes: that is applied again, forward only
        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.AreEqual(1, watcher.Sync(), "only the ticket status is taken over");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var inProgress));
        Assert.AreEqual(ErrorStatus.InProgress, inProgress.Status);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, inProgress.TicketStatus);
        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben));
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var again));
        Assert.AreEqual(ErrorStatus.Resolved, again.Status);
    }

    [TestMethod]
    public void UT_TCK_18_A_new_assignee_after_a_reopen_is_applied_as_the_mapping_says()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Gil)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual("gil", stored.AssigneeName);
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status, "the ticket changed and says Done");
    }

    [TestMethod]
    public void UT_TCK_19_A_resolved_error_whose_ticket_is_gone_notes_it_and_stays_resolved_and_a_reopen_stays()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        source.Tickets.Clear();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        Assert.AreEqual(1, watcher.Sync(), "second miss");

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
        Assert.AreEqual(TicketStatuses.ARCHIVED, stored.TicketStatus);
        Assert.AreEqual(ErrorEventTypes.TICKET_REMOVED, stored.Events.Last().EventType);
        Assert.AreEqual(1, stored.Events.Count(e => e.EventType == ErrorEventTypes.STATUS_CHANGED), "only the change to resolved by the Done ticket");

        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", stored.Version, "not fixed").Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var reopened));
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
        Assert.AreEqual(reopened.Version, after.Version);
    }

    [TestMethod]
    public void UT_TCK_20_A_second_ticket_takes_the_error_only_after_the_linked_one_is_noted_as_gone()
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

        // the linked ticket is noted as gone (archived): the other one may take over
        Assert.AreEqual(1, watcher.Sync(), "second miss: the error is resolved and the ticket status is Archived");
        Assert.AreEqual(1, watcher.Sync(), "now the other ticket takes over");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var taken));
        Assert.AreEqual(otherGuid, taken.TicketGuid);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, taken.TicketStatus);
    }

    [TestMethod]
    public void UT_TCK_21_An_assignment_in_emt_after_a_reopen_is_not_taken_for_a_ticket_change()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var reopened));
        Assert.IsTrue(env.Errors.Assign(TestEnvironment.Ben, error.Id, TestEnvironment.Gil, reopened.Version).Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var assigned));

        Assert.AreEqual(0, watcher.Sync());
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
        Assert.AreEqual(TestEnvironment.Gil, after.AssigneeUserId, "the assignee of EMT stays");
        Assert.AreEqual(assigned.Version, after.Version);

        // the assignee of the ticket really changes: that is applied
        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Hana));
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var changed));
        Assert.AreEqual(TestEnvironment.Hana, changed.AssigneeUserId);
        Assert.AreEqual(ErrorStatus.Resolved, changed.Status);
    }

    [TestMethod]
    public void UT_TCK_22_An_error_saved_before_the_ticket_assignee_was_recorded_takes_it_as_seen_without_a_status_change()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var old));
        old.TicketAssigneeKnown = false;
        old.TicketAssigneeUserId = null;
        env.Index.Set(old);

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);
        Assert.IsTrue(after.TicketAssigneeKnown);
        Assert.AreEqual(TestEnvironment.Ben, after.TicketAssigneeUserId);
        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)), "now nothing to do");
    }

    [TestMethod]
    public void UT_TCK_23_The_ticket_assignee_survives_the_ilp_mapper_and_a_missing_key_is_unknown()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        var state = ErrorRecordIlpMapper.ToIlpState(stored);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var parsed));
        Assert.IsTrue(parsed.TicketAssigneeKnown);
        Assert.AreEqual(TestEnvironment.Ben, parsed.TicketAssigneeUserId);

        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_ASSIGNEE_USER_ID), out _);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var old));
        Assert.IsFalse(old.TicketAssigneeKnown);
        Assert.IsNull(old.TicketAssigneeUserId);
    }

    [TestMethod]
    public void UT_TCK_24_A_ticket_gone_after_it_said_done_leaves_a_reopened_error_alone()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        var watcher = Watcher(env, source);
        Assert.AreEqual(1, watcher.Sync());
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Reopen", resolved.Version, "not fixed").Successful);
        source.Tickets.Clear();

        Assert.AreEqual(0, watcher.Sync(), "first miss");
        Assert.AreEqual(1, watcher.Sync(), "second miss: only noted");
        Assert.AreEqual(0, watcher.Sync());

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status);
        Assert.AreEqual(TicketStatuses.ARCHIVED, stored.TicketStatus);
        Assert.AreEqual(ErrorEventTypes.TICKET_REMOVED, stored.Events.Last().EventType);
    }

    private static FakeNotificationPublisher AttachNotifications(TestEnvironment env)
    {
        var publisher = new FakeNotificationPublisher();
        env.Errors.AddObserver(new NotificationObserver(publisher, env.Errors, env.Permissions.HasPermission, () => env.Permissions.GetUsersWithPermission(FSDEV.MOD.Emt.Emt.Constants.Permissions.MANAGE_ERRORS), CancellationToken.None, true));
        return publisher;
    }

    [TestMethod]
    public void UT_TCK_25_The_migration_of_the_seen_assignee_publishes_no_notification_and_keeps_the_version()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var old));
        old.TicketAssigneeKnown = false;
        old.TicketAssigneeUserId = null;
        env.Index.Set(old);
        var publisher = AttachNotifications(env);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)), "the seen assignee is saved");

        Assert.AreEqual(0, publisher.Published.Count);
        Assert.AreEqual(0, publisher.Archived.Count);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.IsTrue(after.TicketAssigneeKnown);
        Assert.AreEqual(old.Version, after.Version, "bookkeeping keeps the version");
        Assert.AreEqual(old.Events.Count, after.Events.Count);
        Assert.AreEqual(ErrorChangeType.Refreshed, env.Observer.Changes.Last().Item2);
    }

    [TestMethod]
    public void UT_TCK_26_An_assignment_in_emt_that_the_ticket_repeats_publishes_nothing_new()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));
        Assert.IsTrue(env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Acknowledge", linked.Version, null).Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var acknowledged));
        Assert.IsTrue(env.Errors.Assign(TestEnvironment.Ben, error.Id, TestEnvironment.Gil, acknowledged.Version).Successful);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var assigned));
        var publisher = AttachNotifications(env);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Gil)), "the seen assignee is saved");

        Assert.AreEqual(0, publisher.Published.Count, "nobody is told a second time");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(assigned.Version, after.Version);
        Assert.AreEqual(TestEnvironment.Gil, after.TicketAssigneeUserId);
    }

    [TestMethod]
    public void UT_TCK_27_A_real_status_change_of_the_ticket_still_publishes_and_the_same_ticket_again_does_not()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Gil));
        var publisher = AttachNotifications(env);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Gil)));
        var published = publisher.Published.Count;
        Assert.IsTrue(published > 0, "the status change is told");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(ErrorStatus.InProgress, after.Status);

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Gil)));
        Assert.AreEqual(published, publisher.Published.Count);
    }

    [TestMethod]
    public void UT_TCK_28_A_first_sight_of_a_ticket_without_assignee_keeps_the_assignee_set_in_emt()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        Assert.IsTrue(env.Errors.Assign(TestEnvironment.Ben, error.Id, TestEnvironment.Gil, error.Version).Successful);

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(TestEnvironment.Gil, stored.AssigneeUserId, "the ticket has none, the assignee of EMT stays");
        Assert.IsTrue(stored.TicketAssigneeKnown);
        Assert.IsNull(stored.TicketAssigneeUserId);
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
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
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status);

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
