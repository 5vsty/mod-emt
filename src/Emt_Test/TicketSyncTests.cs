using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using FSDEV.MOD.Emt.Emt_Server.Tickets;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>The errors follow their tickets of the ticketing module (docs/TICKETING-INTEGRATION-PLAN.md, 4.2 and 4.3).</summary>
[TestClass]
public class TicketSyncTests
{
    private static readonly Guid TicketGuid = Guid.Parse("c0000000-0000-0000-0000-000000000001");

    private static TicketSnapshot Ticket(string status, Guid? assignee = null, bool archived = false, string number = "TI00000001", Guid? guid = null)
    {
        return new TicketSnapshot(guid ?? TicketGuid, number, status, assignee, archived);
    }

    [TestMethod]
    [DataRow(ErrorStatus.New, TicketStatuses.OPEN, false, null)]
    [DataRow(ErrorStatus.New, TicketStatuses.OPEN, true, ErrorStatus.Acknowledged)]
    [DataRow(ErrorStatus.New, TicketStatuses.IN_PROGRESS, true, ErrorStatus.InProgress)]
    [DataRow(ErrorStatus.New, TicketStatuses.DONE, true, ErrorStatus.Resolved)]
    [DataRow(ErrorStatus.Acknowledged, TicketStatuses.IN_PROGRESS, true, ErrorStatus.InProgress)]
    [DataRow(ErrorStatus.InProgress, TicketStatuses.DONE, true, ErrorStatus.Resolved)]
    [DataRow(ErrorStatus.InProgress, TicketStatuses.OPEN, true, null)]
    [DataRow(ErrorStatus.Resolved, TicketStatuses.IN_PROGRESS, true, null)]
    [DataRow(ErrorStatus.Resolved, TicketStatuses.DONE, true, null)]
    [DataRow(ErrorStatus.Closed, TicketStatuses.DONE, true, null)]
    [DataRow(ErrorStatus.Rejected, TicketStatuses.IN_PROGRESS, true, null)]
    [DataRow(ErrorStatus.Cancelled, TicketStatuses.OPEN, true, null)]
    [DataRow(ErrorStatus.New, "Unknown", true, null)]
    public void UT_TKT_01_The_status_only_moves_forward_and_final_errors_stay(ErrorStatus current, string ticketStatus, bool hasAssignee, ErrorStatus? expected)
    {
        Assert.AreEqual(expected, TicketStatusMapping.GetTarget(current, ticketStatus, hasAssignee));
    }

    [TestMethod]
    public void UT_TKT_02_A_ticket_without_assignee_is_linked_and_changes_nothing_else()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(TicketGuid, stored.TicketGuid);
        Assert.AreEqual("TI00000001", stored.TicketNumber);
        Assert.AreEqual(TicketStatuses.OPEN, stored.TicketStatus);
        Assert.AreEqual(ErrorStatus.New, stored.Status);
        Assert.IsNull(stored.AssigneeUserId);
        Assert.AreEqual(ErrorEventTypes.TICKET_LINKED, stored.Events.Last().EventType);
        Assert.AreEqual("TI00000001", stored.Events.Last().Text);
        Assert.AreEqual(ErrorService.TICKETING_ACTOR_NAME, stored.LastChangedByName);
        Assert.AreEqual(error.Version + 1, stored.Version);
        Assert.AreEqual(stored.Version, env.Store.Records[error.Id].Version, "written to the store");
    }

    [TestMethod]
    public void UT_TKT_03_An_assigned_ticket_acknowledges_the_error_and_the_assignment_is_the_last_event()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Acknowledged, stored.Status);
        Assert.AreEqual(TestEnvironment.Ben, stored.AssigneeUserId);
        Assert.AreEqual("ben", stored.AssigneeName);
        CollectionAssert.AreEqual(
            new[] { ErrorEventTypes.CREATED, ErrorEventTypes.TICKET_LINKED, ErrorEventTypes.STATUS_CHANGED, ErrorEventTypes.ASSIGNED },
            stored.Events.Select(e => e.EventType).ToArray());
        var status = stored.Events.Single(e => e.EventType == ErrorEventTypes.STATUS_CHANGED);
        Assert.AreEqual("NEW", status.FromValue);
        Assert.AreEqual("ACKNOWLEDGED", status.ToValue);
        Assert.AreEqual(Guid.Empty, status.UserId, "nobody of EMT did it");
        Assert.AreEqual(0, stored.FinalizedAt);
    }

    [TestMethod]
    public void UT_TKT_04_The_error_follows_the_ticket_through_in_progress_to_resolved()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var inProgress));
        Assert.AreEqual(ErrorStatus.InProgress, inProgress.Status);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, inProgress.TicketStatus);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.DONE, TestEnvironment.Ben)));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Status);
        Assert.AreEqual(TicketStatuses.DONE, resolved.TicketStatus);
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, resolved.Events.Last().EventType, "the reporter is told about the status");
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
    public void UT_TKT_06_A_ticket_that_goes_back_does_not_move_the_error_back_but_the_assignee_is_taken_over()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Gil)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.InProgress, stored.Status, "never back");
        Assert.AreEqual(TicketStatuses.OPEN, stored.TicketStatus, "what the ticket says is shown");
        Assert.AreEqual("gil", stored.AssigneeName);
    }

    [TestMethod]
    public void UT_TKT_07_An_unassigned_ticket_clears_the_assignee()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN)));

        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.IsNull(stored.AssigneeUserId);
        Assert.AreEqual(string.Empty, stored.AssigneeName);
        Assert.AreEqual("ben", stored.Events.Last().FromValue);
        Assert.AreEqual("-", stored.Events.Last().ToValue);
    }

    [TestMethod]
    public void UT_TKT_08_Final_errors_and_unknown_errors_are_left_alone()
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
    public void UT_TKT_09_Observers_get_the_change_and_the_notification_rules_see_the_assignment_last()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben)));

        var (changed, type) = env.Observer.Changes.Last();
        Assert.AreEqual(ErrorChangeType.Updated, type);
        var messages = NotificationRecipients.Resolve(changed, type, env.Permissions.HasPermission, () => []);
        var toAssignee = messages.Single(message => message.UserId == TestEnvironment.Ben);
        Assert.AreEqual(NotificationKinds.ASSIGNED, toAssignee.Kind, "the assignee is told it is assigned to him");
        Assert.AreEqual("ben", toAssignee.Detail);
        var toReporter = messages.Single(message => message.UserId == TestEnvironment.Anna);
        Assert.AreEqual(NotificationKinds.ASSIGNEE_CHANGED, toReporter.Kind, "the reporter is told who the handler is");
    }

    [TestMethod]
    public void UT_TKT_10_The_ticket_of_an_error_survives_the_ilp_mapper_and_old_errors_have_none()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        var state = ErrorRecordIlpMapper.ToIlpState(stored);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var parsed));
        Assert.AreEqual(TicketGuid, parsed.TicketGuid);
        Assert.AreEqual("TI00000001", parsed.TicketNumber);
        Assert.AreEqual(TicketStatuses.IN_PROGRESS, parsed.TicketStatus);

        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_GUID), out _);
        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_NUMBER), out _);
        _ = state.Remove(new StringState(ErrorRecordIlpMapper.Keys.TICKET_STATUS), out _);
        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var old), "an error saved before the ticketing link is still readable");
        Assert.IsNull(old.TicketGuid);
        Assert.AreEqual(string.Empty, old.TicketNumber);
    }

    [TestMethod]
    public void UT_TKT_11_The_summary_and_the_list_row_carry_the_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        Assert.AreEqual("-", ErrorListTable.ToRow(error)[ErrorListTable.TICKET_NUMBER], "a value that is not set is a dash, for the filter");
        Assert.AreEqual("-", ErrorListTable.ToRow(error)[ErrorListTable.TICKET_STATUS], "no ticket, no status");
        Assert.AreEqual(string.Empty, error.ToSummaryJson().Value<string>("TicketId"));

        _ = env.Errors.ApplyTicket(error.Id, Ticket(TicketStatuses.OPEN, TestEnvironment.Ben));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));

        Assert.AreEqual("TI00000001", ErrorListTable.ToRow(stored)[ErrorListTable.TICKET_NUMBER]);
        Assert.AreEqual(TicketStatuses.OPEN, ErrorListTable.ToRow(stored)[ErrorListTable.TICKET_STATUS], "the row carries the ticket status");
        var summary = stored.ToSummaryJson();
        Assert.AreEqual(TicketGuid.ToString(), summary.Value<string>("TicketId"));
        Assert.AreEqual("TI00000001", summary.Value<string>("TicketNumber"));
        Assert.AreEqual(TicketStatuses.OPEN, summary.Value<string>("TicketStatus"));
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
        source.Tickets.Add(new TicketReference(first.Id, Ticket(TicketStatuses.IN_PROGRESS, TestEnvironment.Ben)));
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
        Assert.AreEqual(ErrorStatus.InProgress, a.Status);
        Assert.IsTrue(env.Index.TryGet(second.Id, out var b));
        Assert.AreEqual(ErrorStatus.Acknowledged, b.Status);
        Assert.AreEqual("TI00000002", b.TicketNumber);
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
