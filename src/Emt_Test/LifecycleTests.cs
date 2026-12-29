using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>FEATURE-2026-007 (B1): the lifecycle is Active → RESOLVED (error manager, ticket) / CANCELLED (reporter); older statuses are only read.</summary>
[TestClass]
public class LifecycleTests
{
    private static readonly Dictionary<ErrorStatus, ErrorAction[]> ExpectedActions = new()
    {
        [ErrorStatus.New] = [ErrorAction.Resolve, ErrorAction.Cancel],
        [ErrorStatus.Acknowledged] = [ErrorAction.Resolve, ErrorAction.Cancel],
        [ErrorStatus.InProgress] = [ErrorAction.Resolve, ErrorAction.Cancel],
        [ErrorStatus.Resolved] = [],
        [ErrorStatus.Closed] = [],
        [ErrorStatus.Rejected] = [],
        [ErrorStatus.Cancelled] = [],
    };

    [TestMethod]
    public void UT_LC_01_Resolve_records_the_user_and_ends_the_error_with_an_optional_text()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        var resolved = env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, null);

        Assert.IsTrue(resolved.Successful, resolved.Reason);
        Assert.AreEqual(ErrorStatus.Resolved, resolved.Value!.Status);
        Assert.IsTrue(resolved.Value.FinalizedAt > 0, "RESOLVED is an end state");
        Assert.AreEqual(2, resolved.Value.Version);
        var change = resolved.Value.Events[^1];
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, change.EventType);
        Assert.AreEqual("ben", change.UserName);
        Assert.AreEqual("NEW", change.FromValue);
        Assert.AreEqual("RESOLVED", change.ToValue);
        Assert.IsNull(change.Text);

        var other = env.Submit();
        var withText = env.Errors.Resolve(TestEnvironment.Ben, other.Id, other.Version, "Reader replaced");
        Assert.AreEqual("Reader replaced", withText.Value!.Events[^1].Text);
    }

    [TestMethod]
    public void UT_LC_02_Transition_table_matches_the_design_for_every_status_and_action()
    {
        foreach (var status in Enum.GetValues<ErrorStatus>())
        {
            foreach (var action in Enum.GetValues<ErrorAction>())
            {
                var allowed = ErrorLifecycle.TryGetTarget(status, action, out _);
                Assert.AreEqual(ExpectedActions[status].Contains(action), allowed, $"{status} + {action}");
            }
        }

        Assert.IsTrue(ErrorLifecycle.TryGetTarget(ErrorStatus.Acknowledged, ErrorAction.Resolve, out var resolved));
        Assert.AreEqual(ErrorStatus.Resolved, resolved);
        Assert.IsTrue(ErrorLifecycle.TryGetTarget(ErrorStatus.InProgress, ErrorAction.Cancel, out var cancelled));
        Assert.AreEqual(ErrorStatus.Cancelled, cancelled);
    }

    [TestMethod]
    public void UT_LC_02_IsEnded_is_resolved_cancelled_and_the_closed_and_rejected_of_older_data()
    {
        foreach (var ended in new[] { ErrorStatus.Resolved, ErrorStatus.Cancelled, ErrorStatus.Closed, ErrorStatus.Rejected })
        {
            Assert.IsTrue(ErrorLifecycle.IsEnded(ended), ended.ToString());
            Assert.IsFalse(ErrorLifecycle.IsActive(ended), ended.ToString());
        }

        foreach (var active in new[] { ErrorStatus.New, ErrorStatus.Acknowledged, ErrorStatus.InProgress })
        {
            Assert.IsTrue(ErrorLifecycle.IsActive(active), $"{active} is read as active");
        }
    }

    [TestMethod]
    public void UT_LC_03_Resolve_needs_the_permission_a_known_error_and_the_current_version()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.Resolve(TestEnvironment.Anna, error.Id, error.Version, null).Reason, "a reporter cannot resolve");
        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.Resolve(TestEnvironment.Dora, error.Id, error.Version, null).Reason);
        Assert.AreEqual(Reasons.NOT_FOUND, env.Errors.Resolve(TestEnvironment.Ben, Guid.NewGuid(), 1, null).Reason);
        Assert.AreEqual(Reasons.VALIDATION_FAILED, env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, new string('x', Constants.Limits.MAX_NOTE_LENGTH + 1)).Reason);
        Assert.AreEqual(Reasons.CONFLICT, env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version + 5, null).Reason);
        Assert.AreEqual(ErrorStatus.New, env.Index.TryGet(error.Id, out var stored) ? stored.Status : default, "nothing changed");
    }

    [TestMethod]
    public void UT_LC_04_The_reporter_cancels_an_active_error_without_a_reason()
    {
        var env = new TestEnvironment();
        var errorA = env.Submit();
        var errorB = env.Submit();

        var cancelledA = env.Errors.Cancel(TestEnvironment.Anna, errorA.Id, errorA.Version, "");
        Assert.IsTrue(cancelledA.Successful, cancelledA.Reason);
        Assert.AreEqual(ErrorStatus.Cancelled, cancelledA.Value!.Status);
        Assert.IsTrue(cancelledA.Value.FinalizedAt > 0);

        var cancelledB = env.Errors.Cancel(TestEnvironment.Anna, errorB.Id, errorB.Version, "Reported twice");
        Assert.IsTrue(cancelledB.Successful, cancelledB.Reason);
        Assert.AreEqual("Reported twice", cancelledB.Value!.Events[^1].Text);
    }

    [TestMethod]
    public void UT_LC_04_An_error_of_an_older_version_that_was_acknowledged_or_in_progress_is_active_and_can_be_cancelled()
    {
        var env = new TestEnvironment();
        var acknowledged = env.SetLegacyStatus(env.Submit(), ErrorStatus.Acknowledged);
        var inProgress = env.SetLegacyStatus(env.Submit(), ErrorStatus.InProgress);

        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Anna, acknowledged.Id, acknowledged.Version, null).Successful);
        Assert.IsTrue(env.Errors.Resolve(TestEnvironment.Ben, inProgress.Id, inProgress.Version, null).Successful);
    }

    [TestMethod]
    public void UT_LC_04_Only_the_reporter_cancels_a_manager_does_not()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.AreEqual(Reasons.NOT_REPORTER, env.Errors.Cancel(TestEnvironment.Ben, error.Id, error.Version, "x").Reason, "FEATURE-2026-007: the manager has Resolve instead");
        Assert.AreEqual(Reasons.NOT_REPORTER, env.Errors.Cancel(TestEnvironment.Chris, error.Id, error.Version, "x").Reason, "another reporter");
        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.Cancel(TestEnvironment.Dora, error.Id, error.Version, "x").Reason);
        Assert.AreEqual(ErrorStatus.New, env.Index.TryGet(error.Id, out var stored) ? stored.Status : default);
    }

    [TestMethod]
    public void UT_LC_04_Cancel_is_refused_while_the_error_has_a_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var linked = env.Errors.ApplyTicket(error.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000001", TicketStatuses.OPEN, null, false));
        Assert.IsTrue(linked);
        Assert.IsTrue(env.Index.TryGet(error.Id, out var withTicket));

        var result = env.Errors.Cancel(TestEnvironment.Anna, error.Id, withTicket.Version, "x");

        Assert.IsFalse(result.Successful);
        Assert.AreEqual(Reasons.HAS_TICKET, result.Reason);
        Assert.AreEqual("HasTicket", Reasons.HAS_TICKET, "the wire value of the contract");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status, "the error is not cancelled");
        Assert.AreEqual(withTicket.Version, stored.Version);
    }

    [TestMethod]
    public void UT_LC_05_Ended_errors_refuse_every_action()
    {
        var env = new TestEnvironment();
        var resolved = env.Errors.Resolve(TestEnvironment.Ben, env.Submit().Id, 1, "done").Value!;
        var cancelled = env.Errors.Cancel(TestEnvironment.Anna, env.Submit().Id, 1, null).Value!;
        var closed = env.SetLegacyStatus(env.Submit(), ErrorStatus.Closed, env.Clock.UtcNowMs);
        var rejected = env.SetLegacyStatus(env.Submit(), ErrorStatus.Rejected, env.Clock.UtcNowMs);

        foreach (var ended in new[] { resolved, cancelled, closed, rejected })
        {
            Assert.AreEqual(Reasons.INVALID_TRANSITION, env.Errors.Resolve(TestEnvironment.Ben, ended.Id, ended.Version, "text").Reason, $"{ended.Status} resolve");
            Assert.AreEqual(Reasons.INVALID_TRANSITION, env.Errors.Cancel(TestEnvironment.Anna, ended.Id, ended.Version, "text").Reason, $"{ended.Status} cancel");
            Assert.AreEqual(0, env.Errors.GetDetail(TestEnvironment.Ben, ended.Id).Value!.AllowedActions.Count, $"{ended.Status} offers no action");
        }
    }

    [TestMethod]
    public void UT_LC_06_A_resolved_error_is_neither_reopened_nor_removed_by_the_retention()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var resolved = env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, "Done").Value!;

        env.Clock.AdvanceDays(800);
        _ = env.Retention.RunOnce();

        // RESOLVED is not a final status for the retention (BR-21, AC-83): the resolved error stays however old it is
        Assert.IsTrue(env.Index.TryGet(error.Id, out _));
        Assert.AreEqual(0, env.Store.Deleted.Count(id => id == resolved.Id));
    }

    [TestMethod]
    public void UT_LC_Allowed_actions_follow_the_role_the_ticket_and_the_status()
    {
        CollectionAssert.AreEqual(new[] { ErrorAction.Cancel }, ErrorLifecycle.GetAllowedActions(ErrorStatus.New, isManager: false, isReporter: true, hasTicket: false));
        Assert.AreEqual(0, ErrorLifecycle.GetAllowedActions(ErrorStatus.New, isManager: false, isReporter: true, hasTicket: true).Count, "the reporter cannot cancel with a ticket");
        Assert.AreEqual(0, ErrorLifecycle.GetAllowedActions(ErrorStatus.New, isManager: false, isReporter: false, hasTicket: false).Count);

        CollectionAssert.AreEqual(new[] { ErrorAction.CreateTicket, ErrorAction.Resolve }, ErrorLifecycle.GetAllowedActions(ErrorStatus.New, isManager: true, isReporter: false, hasTicket: false));
        CollectionAssert.AreEqual(new[] { ErrorAction.Resolve }, ErrorLifecycle.GetAllowedActions(ErrorStatus.InProgress, isManager: true, isReporter: false, hasTicket: true), "the ticket exists: no second one");
        CollectionAssert.AreEqual(new[] { ErrorAction.CreateTicket, ErrorAction.Resolve, ErrorAction.Cancel }, ErrorLifecycle.GetAllowedActions(ErrorStatus.Acknowledged, isManager: true, isReporter: true, hasTicket: false));
    }

    [TestMethod]
    public void UT_LC_Allowed_actions_of_the_detail_response_use_the_wire_names_of_the_contract()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        var manager = env.Errors.GetDetail(TestEnvironment.Ben, error.Id).Value!;
        CollectionAssert.AreEqual(new[] { "CreateTicket", "Resolve" }, manager.AllowedActions.Select(action => action.ToWire()).ToArray());

        var reporter = env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!;
        CollectionAssert.AreEqual(new[] { "Cancel" }, reporter.AllowedActions.Select(action => action.ToWire()).ToArray());

        var both = env.Submit(TestEnvironment.Hana);
        CollectionAssert.AreEqual(new[] { "CreateTicket", "Resolve", "Cancel" }, env.Errors.GetDetail(TestEnvironment.Hana, both.Id).Value!.AllowedActions.Select(action => action.ToWire()).ToArray());

        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000002", TicketStatuses.OPEN, null, false)));
        CollectionAssert.AreEqual(new[] { "Resolve" }, env.Errors.GetDetail(TestEnvironment.Ben, error.Id).Value!.AllowedActions.Select(action => action.ToWire()).ToArray(), "with a ticket: no CreateTicket");
        Assert.AreEqual(0, env.Errors.GetDetail(TestEnvironment.Anna, error.Id).Value!.AllowedActions.Count, "with a ticket: no Cancel");
    }

    [TestMethod]
    public void UT_CONC_01_Stale_version_is_a_conflict_that_names_the_user_who_changed_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        var benResolves = env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, null);
        Assert.IsTrue(benResolves.Successful);

        var gilResolves = env.Errors.Resolve(TestEnvironment.Gil, error.Id, error.Version, "x");

        Assert.AreEqual(Reasons.CONFLICT, gilResolves.Reason);
        Assert.AreEqual("ben", gilResolves.ConflictByName);
        Assert.AreEqual(ErrorStatus.Resolved, gilResolves.Value!.Status, "the response carries the current error");
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.Resolved, stored.Status);
    }

    [TestMethod]
    public void UT_CONC_02_Two_parallel_changes_with_the_same_version_only_one_succeeds()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        using var start = new ManualResetEventSlim(false);

        var tasks = new[] { TestEnvironment.Ben, TestEnvironment.Gil }.Select(user => Task.Run(() =>
        {
            start.Wait();
            return env.Errors.Resolve(user, error.Id, error.Version, null);
        })).ToArray();
        start.Set();
        Task.WaitAll(tasks);

        Assert.AreEqual(1, tasks.Count(t => t.Result.Successful));
        Assert.AreEqual(1, tasks.Count(t => t.Result.Reason == Reasons.CONFLICT));
        Assert.IsTrue(env.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(2, stored.Version);
        Assert.AreEqual(2, stored.Events.Count);
    }

    [TestMethod]
    public void UT_ERR_10_Every_change_adds_exactly_one_event_with_before_and_after()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        var resolved = env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, "Looking into it").Value!;

        Assert.AreEqual(2, resolved.Events.Count);
        CollectionAssert.AreEqual(new[] { 1, 2 }, resolved.Events.Select(e => e.Seq).ToArray());
        Assert.AreEqual(ErrorEventTypes.STATUS_CHANGED, resolved.Events[1].EventType);
        Assert.AreEqual("Resolve", resolved.Events[1].Action);
        Assert.AreEqual("NEW", resolved.Events[1].FromValue);
        Assert.AreEqual("RESOLVED", resolved.Events[1].ToValue);
        Assert.AreEqual("Looking into it", resolved.Events[1].Text);
        Assert.IsTrue(resolved.Events.All(e => e.At > 0 && e.UserName.Length > 0));
    }

    [TestMethod]
    public void UT_LC_07_The_resolve_message_answers_with_the_change_response_of_the_cancel()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);

        // the page sends a token of its own as the value of the function and matches the response with it (utils/requests.ts)
        var token = Guid.NewGuid().ToString();
        var context = TestEnvironment.CreateContext(TestEnvironment.Ben, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.RESOLVE_ERROR] = token,
            ["ErrorId"] = error.Id.ToString(),
            ["ExpectedVersion"] = error.Version,
        });
        handler.RegisterHandlers();
        handler.HandleMessage(context);

        var response = (JObject)context.ResponseQueue.Single()[0];

        Assert.IsTrue(response["Successful"]!.Value<bool>());
        Assert.AreEqual(token, response[Constants.Frontend.Responses.CHANGE_ERROR]!.Value<string>(), "the token of the request, not the ErrorId (D-02)");
        Assert.AreEqual("RESOLVED", response["Error"]!["Status"]!.Value<string>());
        Assert.AreEqual(string.Empty, response["Error"]!["ButtonState"]!.Value<string>(), "an ended error has no button");

        var againToken = Guid.NewGuid().ToString();
        var again = TestEnvironment.CreateContext(TestEnvironment.Ben, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.RESOLVE_ERROR] = againToken,
            ["ErrorId"] = error.Id.ToString(),
            ["ExpectedVersion"] = error.Version + 1,
        });
        handler.HandleMessage(again);
        var failure = (JObject)again.ResponseQueue.Single()[0];
        Assert.IsFalse(failure["Successful"]!.Value<bool>());
        Assert.AreEqual(Reasons.INVALID_TRANSITION, failure["Reason"]!.Value<string>());
        Assert.AreEqual(againToken, failure[Constants.Frontend.Responses.CHANGE_ERROR]!.Value<string>(), "a refusal answers the token too");
    }

    [TestMethod]
    public void UT_LC_11_The_cancel_message_answers_with_the_token_of_the_request()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        handler.RegisterHandlers();

        var token = Guid.NewGuid().ToString();
        var context = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.CANCEL_ERROR] = token,
            ["ErrorId"] = error.Id.ToString(),
            ["ExpectedVersion"] = error.Version,
            ["Text"] = string.Empty,
        });
        handler.HandleMessage(context);

        var response = (JObject)context.ResponseQueue.Single()[0];
        Assert.IsTrue(response["Successful"]!.Value<bool>());
        Assert.AreEqual(token, response[Constants.Frontend.Responses.CHANGE_ERROR]!.Value<string>(), "D-02: the page waited 15 s for a response with its token");
        Assert.AreEqual("CANCELLED", response["Error"]!["Status"]!.Value<string>());

        // an older page sent the ErrorId as the value: it still gets it back
        var older = env.Submit(TestEnvironment.Anna);
        var legacy = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.CANCEL_ERROR] = older.Id.ToString(),
            ["ExpectedVersion"] = older.Version,
        });
        handler.HandleMessage(legacy);
        var legacyResponse = (JObject)legacy.ResponseQueue.Single()[0];
        Assert.IsTrue(legacyResponse["Successful"]!.Value<bool>());
        Assert.AreEqual(older.Id.ToString(), legacyResponse[Constants.Frontend.Responses.CHANGE_ERROR]!.Value<string>());
    }

    [TestMethod]
    public void UT_LC_10_Cancel_answers_has_ticket_before_it_compares_the_version()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000008", TicketStatuses.OPEN, null, false)));

        // the page of the reporter is out of date: its version is not the current one
        var stale = env.Errors.Cancel(TestEnvironment.Anna, error.Id, error.Version + 5, null);

        Assert.AreEqual(Reasons.HAS_TICKET, stale.Reason, "not Conflict");
        Assert.IsNotNull(stale.Value, "the reply carries the current error");
        Assert.AreEqual(error.Id, stale.Value.Id);
        Assert.IsNotNull(stale.Value.TicketGuid);

        // somebody else still gets no information about the ticket, and an error without ticket still gives the conflict
        Assert.AreEqual(Reasons.NOT_REPORTER, env.Errors.Cancel(TestEnvironment.Gil, error.Id, stale.Value.Version, null).Reason);
        var other = env.Submit(TestEnvironment.Anna);
        Assert.AreEqual(Reasons.CONFLICT, env.Errors.Cancel(TestEnvironment.Anna, other.Id, other.Version + 5, null).Reason);
    }

    [TestMethod]
    public void UT_LC_08_The_cancel_message_of_an_error_with_a_ticket_answers_has_ticket_and_the_detail_carries_the_ticket()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var ticket = Guid.NewGuid();
        Assert.IsTrue(env.Errors.ApplyTicket(error.Id, new TicketSnapshot(ticket, "TI00000007", TicketStatuses.OPEN, null, false)));
        env.TicketStatuses[ticket] = TicketStatuses.IN_PROGRESS;
        Assert.IsTrue(env.Index.TryGet(error.Id, out var linked));
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        handler.RegisterHandlers();

        var cancel = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.CANCEL_ERROR] = error.Id.ToString(),
            ["ErrorId"] = error.Id.ToString(),
            ["ExpectedVersion"] = linked.Version,
            ["Text"] = "",
        });
        handler.HandleMessage(cancel);
        var refused = (JObject)cancel.ResponseQueue.Single()[0];
        Assert.IsFalse(refused["Successful"]!.Value<bool>());
        Assert.AreEqual("HasTicket", refused["Reason"]!.Value<string>());
        Assert.AreEqual("IN_PROGRESS", refused["Error"]!["ButtonState"]!.Value<string>(), "the reply carries the current error");

        var detail = TestEnvironment.CreateContext(TestEnvironment.Ben, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.GET_ERROR_DETAIL] = error.Id.ToString(),
            ["ErrorId"] = error.Id.ToString(),
        });
        handler.HandleMessage(detail);
        var reply = (JObject)detail.ResponseQueue.Single()[0];
        Assert.AreEqual("TI00000007", reply["Error"]!["TicketNumber"]!.Value<string>());
        Assert.AreEqual("InProgress", reply["Error"]!["TicketStatus"]!.Value<string>());
        Assert.AreEqual("IN_PROGRESS", reply["Error"]!["ButtonState"]!.Value<string>());
        CollectionAssert.AreEqual(new[] { "Resolve" }, reply["AllowedActions"]!.Select(action => action.Value<string>()).ToArray());
    }

    [TestMethod]
    public void UT_LC_09_The_functions_that_the_frontend_does_not_use_any_more_are_not_registered()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        handler.RegisterHandlers();

        foreach (var function in new[] { "funcChangeErrorStatus", "funcAssignError", "funcChangeErrorSeverity", "funcAddErrorNote", "funcGetAssignableUsers", "funcDeleteError" })
        {
            var context = TestEnvironment.CreateContext(TestEnvironment.Ben, new JObject
            {
                ["ID"] = Constants.Frontend.EMT_GUID,
                [function] = error.Id.ToString(),
                ["ErrorId"] = error.Id.ToString(),
            });
            handler.HandleMessage(context);
            Assert.AreEqual(0, context.ResponseQueue.Count(), $"{function} is not answered");
        }

        Assert.IsTrue(env.Index.TryGet(error.Id, out _), "nothing was deleted");
    }
}
