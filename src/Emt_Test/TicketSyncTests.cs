using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using FSDEV.MOD.Emt.Emt_Server.Tickets;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// The errors and their tickets of the ticketing module (docs/TICKETING-INTEGRATION-PLAN.md, 4.2; FEATURE-2026-007 B2-B4): the error only takes over the link to the ticket and
/// is resolved when the ticket is done; the status of the ticket is not copied but read from the watcher.
/// </summary>
[TestClass]
public class TicketSyncTests
{
    private static readonly Guid TicketGuid = Guid.Parse("c0000000-0000-0000-0000-000000000001");

    private static TicketSnapshot Ticket(string status, Guid? assignee = null, bool archived = false, string number = "TI00000001", Guid? guid = null)
    {
        return new TicketSnapshot(guid ?? TicketGuid, number, status, assignee, archived);
    }

    [TestMethod]
    [DataRow(ErrorStatus.New, TicketStatuses.OPEN, false, "TICKET_CREATED")]
    [DataRow(ErrorStatus.New, TicketStatuses.IN_PROGRESS, false, "IN_PROGRESS")]
    [DataRow(ErrorStatus.New, TicketStatuses.DONE, false, "TICKET_CREATED")]
    [DataRow(ErrorStatus.New, "", false, "TICKET_CREATED")]
    public void UT_TKT_01_The_button_state_of_an_active_error_with_a_ticket_follows_the_ticket_status(ErrorStatus status, string ticketStatus, bool unused, string expected)
    {
        Assert.IsFalse(unused);
        Assert.AreEqual(expected, ErrorLifecycle.GetButtonState(status, true, ticketStatus));
    }

    [TestMethod]
    [DataRow(ErrorStatus.New, "REPORTED")]
    [DataRow(ErrorStatus.Acknowledged, "REPORTED")]
    [DataRow(ErrorStatus.InProgress, "REPORTED")]
    [DataRow(ErrorStatus.Resolved, "")]
    [DataRow(ErrorStatus.Cancelled, "")]
    [DataRow(ErrorStatus.Closed, "")]
    [DataRow(ErrorStatus.Rejected, "")]
    public void UT_TKT_01_The_button_state_without_a_ticket_is_reported_while_the_error_is_active(ErrorStatus status, string expected)
    {
        Assert.AreEqual(expected, ErrorLifecycle.GetButtonState(status, false, string.Empty));
        Assert.AreEqual(expected.Length == 0 ? string.Empty : ButtonStates.REPORTED, ErrorLifecycle.GetButtonState(status, false, TicketStatuses.IN_PROGRESS), "without a ticket the status of a ticket is not looked at");
    }

    [TestMethod]
    [DataRow(ErrorStatus.Resolved, TicketStatuses.IN_PROGRESS)]
    [DataRow(ErrorStatus.Cancelled, TicketStatuses.OPEN)]
    [DataRow(ErrorStatus.Closed, TicketStatuses.DONE)]
    [DataRow(ErrorStatus.Rejected, TicketStatuses.IN_PROGRESS)]
    public void UT_TKT_01_An_ended_error_has_no_button_whatever_its_ticket_says(ErrorStatus status, string ticketStatus)
    {
        Assert.AreEqual(ButtonStates.NONE, ErrorLifecycle.GetButtonState(status, true, ticketStatus));
    }

    [TestMethod]
    public void UT_TKT_02_A_ticket_is_linked_and_changes_nothing_else_while_it_is_not_done()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
        Assert.AreEqual("TI00000001", stored.TicketNumber);
        Assert.AreEqual(ErrorStatus.New, stored.Status, "no NEW -> ACKNOWLEDGED any more");
        Assert.IsNull(stored.AssigneeUserId, "the assignee of the ticket is not taken over");
        Assert.AreEqual(ErrorEventTypes.TICKET_LINKED, stored.Events.Last().EventType);
        Assert.AreEqual("TI00000001", stored.Events.Last().Text);
        Assert.AreEqual(ErrorService.TICKETING_ACTOR_NAME, stored.LastChangedByName);
        Assert.AreEqual(error.Version + 1, stored.Version);
        Assert.AreEqual(stored.Version, env.Store.Records[error.Id].Version, "written to the store");
    }

    [TestMethod]
    public void UT_TKT_03_An_in_progress_ticket_does_not_move_the_error_and_writes_nothing_after_the_link()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)), "Open -> InProgress is no change of the error");

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);
        Assert.AreEqual(linked.Version, stored.Version);
        Assert.AreEqual(linked.Events.Count, stored.Events.Count);
        Assert.AreEqual(0, stored.FinalizedAt);
    }

    [TestMethod]
    public void UT_TKT_04_A_ticket_that_is_done_resolves_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
        Assert.IsTrue(resolved.FinalizedAt > 0, "RESOLVED is an end state");
        var change = resolved.Events.Last();
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, change.EventType);
        Assert.AreEqual("NEW", change.FromValue);
        Assert.AreEqual("RESOLVED", change.ToValue);
        Assert.AreEqual(Guid.Empty, change.UserId, "nobody of EMT did it");
        Assert.AreEqual(ErrorService.TICKETING_ACTOR_NAME, change.UserName);
        Assert.AreEqual("TI00000001", change.Text);
    }

    [TestMethod]
    public void UT_TKT_04_A_ticket_that_is_done_when_it_is_first_seen_links_and_resolves_in_one_write()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
        Assert.AreEqual(TicketGuid, resolved.TicketGuid);
        CollectionAssert.AreEqual(new[] { ErrorEventTypes.CREATED, ErrorEventTypes.TICKET_LINKED, ErrorEventTypes.STATUS_CHANGED }, resolved.Events.Select(e => e.EventType).ToArray());
        Assert.AreEqual(error.Version + 1, resolved.Version, "one change, one version");
    }

    [TestMethod]
    public void UT_TKT_05_The_same_ticket_again_changes_nothing()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var before));
        var changes = env.Observer.Changes.Count;

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var after));
        Assert.AreEqual(before.Version, after.Version);
        Assert.AreEqual(before.Events.Count, after.Events.Count);
        Assert.AreEqual(changes, env.Observer.Changes.Count, "nobody is told twice");
    }

    [TestMethod]
    [DataRow(TicketStatuses.OPEN)]
    [DataRow(TicketStatuses.IN_PROGRESS)]
    public void UT_TKT_06_A_ticket_that_is_opened_again_makes_the_error_active_again(string ticketStatus)
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(ticketStatus)));
        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(ticketStatus)), "only once");

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);
        Assert.AreEqual(0, stored.FinalizedAt);
        Assert.AreEqual(resolved.Version + 1, stored.Version);
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
        Assert.AreEqual("RESOLVED", stored.Events.Last().FromValue);
        Assert.AreEqual("NEW", stored.Events.Last().ToValue);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE)), "done again");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var again));
        Assert.AreEqual(ErrorStatus.Resolved, again.Status);
    }

    [TestMethod]
    public void UT_TKT_06_The_error_stays_ended_when_it_was_reported_again_also_after_the_new_one_ended()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE));
        var newer = env.Submit();

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS)));

        _ = env.Errors.Resolve(TestEnvironment.Ben, newer.Id, newer.Version, null);
        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
    }

    [TestMethod]
    public void UT_TKT_06_Another_ticket_does_not_open_an_ended_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE));

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, guid: Guid.NewGuid())));
    }

    [TestMethod]
    public void UT_TKT_16_A_rejected_ticket_cancels_the_error_with_its_reason()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE) with { Resolution = TicketResolutions.REJECTED, Reason = "Kein Fehler" }));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Cancelled, stored.Status);
        Assert.IsTrue(stored.FinalizedAt > 0);
        Assert.AreEqual("TI00000001: Kein Fehler", stored.GetLatestNote());

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS)), "opened again");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var reopened));
        Assert.AreEqual(ErrorStatus.New, reopened.Status);
    }

    [TestMethod]
    public void UT_TKT_17_The_reason_is_the_one_of_the_newest_status_change_that_has_one()
    {
        var ticket = Dictionary("T", ("History", Dictionary("T/History",
            ("a", HistoryEntry("a", 2, "TransitionReason", "Teil fehlt")),
            ("b", HistoryEntry("b", 4, "TransitionReason", " Kein Fehler ")),
            ("c", HistoryEntry("c", 5, "Status", "Done")))));

        Assert.AreEqual("Kein Fehler", IlpTicketSource.ReadLatestReason(ticket));
        Assert.AreEqual(string.Empty, IlpTicketSource.ReadLatestReason(Dictionary("T")), "a ticket of an older ticketing module");
    }

    private static DictionaryState<StringState, IBaseState> HistoryEntry(string id, long sequence, string fieldId, string value) =>
        Dictionary($"T/History/{id}", ("Sequence", new LongState(sequence)), ("Changes", Dictionary($"T/History/{id}/Changes",
            ("x", Dictionary($"T/History/{id}/Changes/x", ("FieldId", new StringState(fieldId)), ("NewValue", new StringState(value)))))));

    private static DictionaryState<StringState, IBaseState> Dictionary(string path, params (string Key, IBaseState Value)[] entries)
    {
        var state = new DictionaryState<StringState, IBaseState>(path);
        foreach (var (key, value) in entries)
        {
            state.Add(new StringState(key), value);
        }

        return state;
    }

    [TestMethod]
    public void UT_TKT_07_A_manager_who_resolved_the_error_is_not_overruled_by_a_ticket_that_changes_afterwards()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));
        var resolved = env.Errors.Resolve(TestEnvironment.Ben, error.Id, linked.Version, "no ticket needed").Value!;

        Assert.IsFalse(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(resolved.Version, stored.Version);
        Assert.AreEqual(resolved.Events.Count, stored.Events.Count);
    }

    [TestMethod]
    public void UT_TKT_08_Ended_errors_and_unknown_errors_are_left_alone()
    {
        var env = new TestEnvironment();
        var cancelled = env.Submit();
        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Anna, cancelled.Id, cancelled.Version, "reported by mistake").Successful);

        Assert.IsFalse(env.Errors.ApplyTicket(cancelled.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)), "cancelled");
        Assert.IsFalse(env.Errors.ApplyTicket(cancelled.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben, archived: true)), "cancelled, archived ticket");
        Assert.IsFalse(env.Errors.ApplyTicket(Guid.NewGuid(), Ticket(TicketStatuses.DONE, TestEnvironment.Ben)), "unknown error");

        Assert.IsTrue(env.Index.TryGet(cancelled.Id, out var stored));
        Assert.IsNull(stored.TicketGuid);
    }

    [TestMethod]
    public void UT_TKT_09_The_ticket_status_is_read_through_the_lookup_and_not_stored_on_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        Assert.AreEqual(string.Empty, env.Errors.GetTicketStatus(stored), "no snapshot yet");
        Assert.AreEqual("TICKET_CREATED", env.Errors.ToSummaryJson(stored).Value<string>("ButtonState"), "a ticket without a snapshot is Ticket created");

        env.TicketStatuses[TicketGuid] = TicketStatuses.IN_PROGRESS;
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, env.Errors.GetTicketStatus(stored));
        var summary = env.Errors.ToSummaryJson(stored);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, summary.Value<string>("TicketStatus"));
        Assert.AreEqual("IN_PROGRESS", summary.Value<string>("ButtonState"));
        Assert.AreEqual(error.Version + 1, stored.Version, "the status of the ticket did not write the error");

        env.TicketStatuses[TicketGuid] = TicketStatuses.OPEN;
        Assert.AreEqual("TICKET_CREATED", env.Errors.ToSummaryJson(stored).Value<string>("ButtonState"), "back to Open");

        var detail = env.Errors.GetDetail(TestEnvironment.Ben, error.Id).Value!;
        Assert.AreEqual(TicketStatuses.OPEN, detail.TicketStatus);
    }

    [TestMethod]
    public void UT_TKT_10_The_ticket_link_of_an_error_survives_the_ilp_mapper_and_the_status_keys_are_not_written_or_read()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        var state = ErrorRecordIlpMapper.ToIlpState(stored);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var parsed));
        Assert.AreEqual(TicketGuid, parsed.TicketGuid);
        Assert.AreEqual("TI00000001", parsed.TicketNumber);
        Assert.IsFalse(state.ContainsKey(new StringState("TicketStatus")), "FEATURE-2026-007: not written any more");
        Assert.IsFalse(state.ContainsKey(new StringState("TicketAssigneeUserId")), "FEATURE-2026-007: not written any more");

        // an error that an earlier version wrote still has these keys: they are ignored
        state[new StringState("TicketStatus")] = new StringState("InProgress");
        state[new StringState("TicketAssigneeUserId")] = new StringState(TestEnvironment.Ben.ToString());
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var legacy), "an error with the old keys is still readable");
        Assert.AreEqual(TicketGuid, legacy.TicketGuid);

        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_GUID), out _);
        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_NUMBER), out _);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var old), "an error saved before the ticketing link is still readable");
        Assert.IsNull(old.TicketGuid);
        Assert.AreEqual(string.Empty, old.TicketNumber);
    }

    [TestMethod]
    public void UT_TKT_11_The_summary_and_the_table_row_carry_the_ticket_number_and_the_summary_the_button_state()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        Assert.AreEqual("-", MyErrorsTables.ToRow(error)[MyErrorsTables.TICKET_NUMBER], "a value that is not set is a dash, for the filter");
        Assert.AreEqual(string.Empty, error.ToSummaryJson().Value<string>("TicketId"));
        Assert.AreEqual(string.Empty, error.ToSummaryJson().Value<string>("TicketStatus"));
        Assert.AreEqual("REPORTED", error.ToSummaryJson().Value<string>("ButtonState"));

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        Assert.AreEqual("TI00000001", MyErrorsTables.ToRow(stored)[MyErrorsTables.TICKET_NUMBER]);
        var summary = stored.ToSummaryJson(false, TicketStatuses.OPEN);
        Assert.AreEqual(TicketGuid.ToString(), summary.Value<string>("TicketId"));
        Assert.AreEqual("TI00000001", summary.Value<string>("TicketNumber"));
        Assert.AreEqual(TicketStatuses.OPEN, summary.Value<string>("TicketStatus"));
        Assert.AreEqual("TICKET_CREATED", summary.Value<string>("ButtonState"));
    }

    [TestMethod]
    public void UT_TKT_12_The_watcher_applies_the_tickets_of_the_source_and_survives_a_missing_module_and_a_failing_error()
    {
        var env = new TestEnvironment();
        var first = env.Submit();
        var second = env.Submit(TestEnvironment.Chris);
        var source = new FakeTicketSource
        {
            Available = false,
        };
        source.Tickets.Add(new TicketReference(first.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        source.Tickets.Add(new TicketReference(second.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Gil, number: "TI00000002", guid: Guid.Parse("c0000000-0000-0000-0000-000000000002"))));
        var failing = first.Id;
        var watcher = new TicketWatcher(source, (id, ticket) => id == failing && source.FailFirst ? throw new InvalidOperationException("boom") : env.Errors.ApplyTicket(id, ticket), CancellationToken.None);

        Assert.AreEqual(0, watcher.Sync(), "the ticketing module is not installed");

        source.Available = true;
        source.FailFirst = true;
        Assert.AreEqual(1, watcher.Sync(), "the failing one is skipped, the other is applied");
        source.FailFirst = false;
        Assert.AreEqual(1, watcher.Sync(), "the next run applies the one that failed");
        Assert.AreEqual(0, watcher.Sync(), "nothing left to do");

        Assert.IsTrue(env.Index.TryGet(first.Id, out var a));
        Assert.AreEqual(ErrorStatus.Resolved, a.Status);
        Assert.IsTrue(env.Index.TryGet(second.Id, out var b));
        Assert.AreEqual(ErrorStatus.New, b.Status);
        Assert.AreEqual("TI00000002", b.TicketNumber);
    }

    // ---- the snapshot of the watcher (B3) ----

    [TestMethod]
    public void UT_TKT_13_The_watcher_keeps_the_latest_snapshot_by_ticket_guid_and_does_not_forget_it_when_the_read_fails()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeTicketSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN)));
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None);

        Assert.AreEqual(string.Empty, watcher.GetStatus(TicketGuid), "not read yet");
        _ = watcher.Sync();
        Assert.AreEqual(TicketStatuses.OPEN, watcher.GetStatus(TicketGuid));

        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS));
        _ = watcher.Sync();
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, watcher.GetStatus(TicketGuid));

        source.Available = false;
        _ = watcher.Sync();
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, watcher.GetStatus(TicketGuid), "a read that fails is no read");
        Assert.AreEqual(string.Empty, watcher.GetStatus(Guid.NewGuid()), "an unknown ticket");
    }

    [TestMethod]
    public void UT_TKT_14_A_changed_ticket_status_pushes_the_error_again_without_writing_it()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var source = new FakeTicketSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN)));
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None, ticketChanged: env.Errors.RefreshTicket);
        env.Errors.TicketStatusOf = watcher.GetStatus;
        env.Push.TicketStatusOf = watcher.GetStatus;

        _ = watcher.Sync();
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));
        var changes = env.Observer.Changes.Count;
        env.Sender.Sent.Clear();
        _ = watcher.Sync();
        Assert.AreEqual(changes, env.Observer.Changes.Count, "the same status: nothing");

        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.IN_PROGRESS));
        _ = watcher.Sync();

        Assert.AreEqual(changes + 1, env.Observer.Changes.Count);
        Assert.AreEqual(ErrorChangeType.Refreshed, env.Observer.Changes[^1].Type);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(linked.Version, stored.Version, "the error was not written");
        Assert.AreEqual(linked.Events.Count, stored.Events.Count);
        var push = env.Sender.Sent.Single();
        CollectionAssert.AreEquivalent(new[] { TestEnvironment.Anna, TestEnvironment.Ben, TestEnvironment.Gil, TestEnvironment.Hana }, push.Users.ToArray(), "the reporter and the managers");
        var pushed = (JObject)push.Message[0]["Error"]!;
        Assert.AreEqual("InProgress", pushed.Value<string>("TicketStatus"));
        Assert.AreEqual("IN_PROGRESS", pushed.Value<string>("ButtonState"));
    }

    [TestMethod]
    public void UT_TKT_14_The_first_read_after_the_start_pushes_nothing_and_an_ended_error_is_not_pushed()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var ended = env.Submit(TestEnvironment.Anna);
        var source = new FakeTicketSource();
        var endedGuid = Guid.Parse("c0000000-0000-0000-0000-000000000002");
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN)));
        source.Tickets.Add(new TicketReference(ended.Id, Ticket(TicketStatuses.OPEN, number: "TI00000002", guid: endedGuid)));
        var told = new List<Guid>();
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None, ticketChanged: told.Add);

        _ = watcher.Sync();
        Assert.AreEqual(0, told.Count, "the first read is the start, the pages ask for the data themselves");

        _ = env.Errors.Resolve(TestEnvironment.Ben, ended.Id, env.Index.TryGet(ended.Id, out var current) ? current.Version : 0, null);
        env.Observer.Changes.Clear();
        source.Tickets[1] = new TicketReference(ended.Id, Ticket(TicketStatuses.IN_PROGRESS, number: "TI00000002", guid: endedGuid));
        _ = watcher.Sync();
        CollectionAssert.AreEqual(new[] { endedGuid }, told, "the watcher tells what changed");
        env.Errors.RefreshTicket(endedGuid);
        Assert.AreEqual(0, env.Observer.Changes.Count, "an ended error needs no push");
    }

    [TestMethod]
    public void UT_TKT_14_A_ticket_that_appears_or_vanishes_is_a_change_too()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var source = new FakeTicketSource();
        var told = new List<Guid>();
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None, ticketChanged: told.Add);
        _ = watcher.Sync();

        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN)));
        _ = watcher.Sync();
        CollectionAssert.AreEqual(new[] { TicketGuid }, told, "appeared");

        source.Tickets.Clear();
        told.Clear();
        _ = watcher.Sync();
        CollectionAssert.AreEqual(new[] { TicketGuid }, told, "vanished");
        Assert.AreEqual(string.Empty, watcher.GetStatus(TicketGuid));
    }

    [TestMethod]
    public void UT_TKT_15_An_error_is_found_by_its_ticket_guid()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN));

        var found = env.Index.GetByTicket(TicketGuid);

        Assert.AreEqual(error.Id, found.Single().Id);
        Assert.AreEqual(0, env.Index.GetByTicket(Guid.NewGuid()).Count);
    }

    // ---- the field "Description" of the ticket for the reporter (feedback 2026-12-16) ----

    [TestMethod]
    public void UT_TKT_16_The_watcher_keeps_the_ticket_description_and_a_changed_text_is_no_change_of_the_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var source = new FakeTicketSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN), "Belt replaced"));
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None, ticketChanged: env.Errors.RefreshTicket);

        Assert.AreEqual(string.Empty, watcher.GetDescription(TicketGuid), "not read yet");
        _ = watcher.Sync();
        Assert.AreEqual("Belt replaced", watcher.GetDescription(TicketGuid));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));
        var changes = env.Observer.Changes.Count;

        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.OPEN), "Belt replaced, waiting for the spare part");
        _ = watcher.Sync();
        Assert.AreEqual("Belt replaced, waiting for the spare part", watcher.GetDescription(TicketGuid));
        Assert.AreEqual(changes, env.Observer.Changes.Count, "a new text alone pushes nothing");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(linked.Version, stored.Version, "and writes nothing");

        source.Available = false;
        _ = watcher.Sync();
        Assert.AreEqual("Belt replaced, waiting for the spare part", watcher.GetDescription(TicketGuid), "a read that fails is no read");
        Assert.AreEqual(string.Empty, watcher.GetDescription(Guid.NewGuid()), "an unknown ticket");
    }

    [TestMethod]
    public void UT_TKT_17_The_detail_carries_the_ticket_description_for_the_reporter_and_nothing_without_a_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var descriptions = new Dictionary<Guid, string> { [TicketGuid] = "Sensor cleaned" };
        env.Errors.TicketDescriptionOf = guid => descriptions.TryGetValue(guid, out var text) ? text : string.Empty;

        Assert.AreEqual(string.Empty, env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!.TicketDescription, "no ticket yet");

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));
        Assert.AreEqual("Sensor cleaned", env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!.TicketDescription, "the reporter reads it");
        Assert.AreEqual("Sensor cleaned", env.Errors.GetDetail(TestEnvironment.Ben, error.Id).Value!.TicketDescription, "a manager too");

        env.Errors.TicketDescriptionOf = null;
        Assert.AreEqual(string.Empty, env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!.TicketDescription, "no ticketing");
    }

    [TestMethod]
    public void UT_TKT_20_The_detail_carries_the_name_of_the_ticket_assignee_for_the_reporter()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var source = new FakeTicketSource();
        source.Tickets.Add(new TicketReference(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));
        var watcher = new TicketWatcher(source, env.Errors.ApplyTicket, CancellationToken.None);
        env.Errors.TicketAssigneeOf = watcher.GetAssignee;
        Assert.IsTrue(env.Permissions.TryGetDisplayName(TestEnvironment.Ben, out var ben));

        Assert.AreEqual(string.Empty, AssigneeName(), "no ticket yet");

        _ = watcher.Sync();
        Assert.AreEqual(ben, AssigneeName(), "the reporter reads who handles the ticket");

        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.OPEN));
        _ = watcher.Sync();
        Assert.AreEqual(string.Empty, AssigneeName(), "nobody is assigned any more");

        source.Tickets[0] = new TicketReference(error.Id, Ticket(TicketStatuses.OPEN, Guid.NewGuid()));
        _ = watcher.Sync();
        Assert.AreEqual(string.Empty, AssigneeName(), "a user without a name is never shown as an id");

        env.Errors.TicketAssigneeOf = null;
        Assert.AreEqual(string.Empty, AssigneeName(), "no ticketing");

        string AssigneeName() => env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!.TicketAssigneeName;
    }

    [TestMethod]
    public void UT_TKT_18_The_ilp_source_reads_the_standard_description_field_of_the_ticket()
    {
        var errorId = Guid.NewGuid();
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.TICKETS)
        {
            [new StringState("TI00000001")] = IlpTicket("TI00000001", TicketGuid, errorId, new DictionaryState<StringState, IBaseState>("Values")
            {
                [new StringState(Constants.Ilp.TicketFields.DESCRIPTION_FIELD_ID)] = new StringState("  Motor replaced\nTested  "),
                [new StringState("39716025-69b6-4619-a51f-255e02ef97c6")] = new StringState("a location"),
            }),
            [new StringState("TI00000002")] = IlpTicket("TI00000002", Guid.Parse("c0000000-0000-0000-0000-000000000002"), Guid.NewGuid(), null),
        });

        Assert.IsTrue(new IlpTicketSource(ilp).TryReadTickets(out var tickets, out _));

        Assert.AreEqual(2, tickets.Count);
        var first = tickets.Single(t => t.Ticket.TicketGuid == TicketGuid);
        Assert.AreEqual(errorId, first.ErrorId);
        Assert.AreEqual("Motor replaced\nTested", first.Description, "trimmed, the line breaks kept");
        Assert.AreEqual(string.Empty, tickets.Single(t => t.Ticket.TicketGuid != TicketGuid).Description, "a ticket without values");
    }

    /// <summary>FEATURE-2026-010 E-01: a ticket exactly as TicketStateMapper 4.0.0 of the ticketing module writes it (all fields, absolute nested keys, status as the enum name) links to its error.</summary>
    [TestMethod]
    public void UT_TKT_19_A_ticket_in_the_format_of_the_ticketing_module_4_0_0_is_read_with_its_error_status_and_description()
    {
        const string number = "TI00000007";
        var errorId = Guid.NewGuid();
        var assignee = Guid.NewGuid();
        var path = $"{Constants.Ilp.Paths.TICKETS}/{number}";
        var values = new DictionaryState<StringState, IBaseState>($"{path}/Values")
        {
            [new StringState(Constants.Ilp.TicketFields.DESCRIPTION_FIELD_ID)] = new StringState("Belt torn"),
            [new StringState("39716025-69b6-4619-a51f-255e02ef97c6")] = new StringState("Hall 1"),
        };
        var history = new DictionaryState<StringState, IBaseState>($"{path}/History");
        var ticket = new DictionaryState<StringState, IBaseState>(path)
        {
            [new StringState("TicketGuid")] = new StringState(TicketGuid.ToString()),
            [new StringState("TicketId")] = new StringState(number),
            [new StringState("Revision")] = new LongState(3),
            [new StringState("TypeId")] = new StringState(Guid.NewGuid().ToString()),
            [new StringState("Status")] = new StringState("InProgress"),
            [new StringState("AssigneeUserId")] = new StringState(assignee.ToString()),
            [new StringState("Archived")] = new BoolState(false),
            [new StringState("Source")] = new StringState("Module"),
            [new StringState("SourceReferenceId")] = new StringState(errorId.ToString()),
            [new StringState("CreatedByUserId")] = new StringState(Guid.NewGuid().ToString()),
            [new StringState("CreatedAtUtc")] = new LongState(1_766_000_000_000),
            [new StringState("AcceptedAtUtc")] = new LongState(1_766_000_100_000),
            [new StringState("WorkStartedAtUtc")] = new LongState(1_766_000_200_000),
            [new StringState("CompletedAtUtc")] = new LongState(0),
            [new StringState("ArchivedAtUtc")] = new LongState(0),
            [new StringState("ArchivedByUserId")] = new StringState(string.Empty),
            [new StringState("Values")] = values,
            [new StringState("History")] = history,
        };
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.TICKETS) { [new StringState(number)] = ticket });

        Assert.IsTrue(new IlpTicketSource(ilp).TryReadTickets(out var tickets, out var present));

        var reference = tickets.Single();
        Assert.AreEqual(errorId, reference.ErrorId);
        Assert.AreEqual(TicketGuid, reference.Ticket.TicketGuid);
        Assert.AreEqual(number, reference.Ticket.TicketNumber);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, reference.Ticket.Status);
        Assert.AreEqual(assignee, reference.Ticket.AssigneeUserId);
        Assert.IsFalse(reference.Ticket.Archived);
        Assert.AreEqual("Belt torn", reference.Description);
        CollectionAssert.AreEquivalent(new[] { TicketGuid }, present.ToArray());
    }

    private static DictionaryState<StringState, IBaseState> IlpTicket(string number, Guid ticketGuid, Guid errorId, DictionaryState<StringState, IBaseState>? values)
    {
        var ticket = new DictionaryState<StringState, IBaseState>(number)
        {
            [new StringState("TicketGuid")] = new StringState(ticketGuid.ToString()),
            [new StringState("TicketId")] = new StringState(number),
            [new StringState("Status")] = new StringState(TicketStatuses.OPEN),
            [new StringState("SourceReferenceId")] = new StringState(errorId.ToString()),
        };
        if (values is not null)
        {
            ticket[new StringState("Values")] = values;
        }

        return ticket;
    }

    private sealed class FakeTicketSource : ITicketSource
    {
        public bool Available { get; set; } = true;

        public bool FailFirst { get; set; }

        public List<TicketReference> Tickets { get; } = [];

        public bool TryReadTickets(out List<TicketReference> tickets, out HashSet<Guid> presentGuids)
        {
            tickets = [.. Tickets];
            presentGuids = Tickets.Select(t => t.Ticket.TicketGuid).ToHashSet();
            return Available;
        }
    }
}
