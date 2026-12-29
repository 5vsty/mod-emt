using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class DeleteAndMyErrorsTableTests
{
    // ---- my errors table ----

    [TestMethod]
    public void UT_MY_01_Every_user_has_an_own_stable_table_model_id()
    {
        Assert.AreEqual(MyErrorsTables.GetModelId(TestEnvironment.Anna), MyErrorsTables.GetModelId(TestEnvironment.Anna));
        Assert.AreNotEqual(MyErrorsTables.GetModelId(TestEnvironment.Anna), MyErrorsTables.GetModelId(TestEnvironment.Chris));
    }

    [TestMethod]
    public void UT_MY_02_Get_my_errors_returns_the_list_and_opens_no_table()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        handler.RegisterHandlers();

        var context = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.GET_MY_ERRORS] = "token",
        });
        handler.HandleMessage(context);
        var response = (JObject)context.ResponseQueue.Single()[0];

        var modelId = MyErrorsTables.GetModelId(TestEnvironment.Anna);
        Assert.AreEqual(true, (bool?)response["Successful"]);
        Assert.AreEqual(1, ((JArray)response["Errors"]!).Count);
        Assert.IsNull(response["TableModelId"], "the page does not use the table any more");
        Assert.IsFalse(env.Fes.MessageHandlers.ContainsKey(modelId.ToString()), "no table is created by the poll");

        // an error change does no work for a user who never opened a table
        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Anna, error.Id, error.Version, "mistake").Successful);
        Assert.IsFalse(env.Fes.MessageHandlers.ContainsKey(modelId.ToString()));
    }

    [TestMethod]
    public void UT_MY_02b_Opening_the_table_directly_returns_its_model_id_and_registers_it()
    {
        var env = new TestEnvironment();
        _ = env.Submit(TestEnvironment.Anna);

        Assert.IsTrue(env.MyErrors.TryOpen(TestEnvironment.Anna, out var opened));

        Assert.AreEqual(MyErrorsTables.GetModelId(TestEnvironment.Anna), opened);
        Assert.IsTrue(env.Fes.MessageHandlers.ContainsKey(opened.ToString()), "the table listens for its model id");
    }

    [TestMethod]
    public void UT_MY_03_The_table_holds_the_errors_of_its_user_only()
    {
        var env = new TestEnvironment();
        var own = env.Submit(TestEnvironment.Anna);
        _ = env.Submit(TestEnvironment.Chris);

        var rows = env.MyErrors.GetErrorsOf(TestEnvironment.Anna);

        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(own.Id, rows[0].Id);
    }

    // ---- "Alle Meldungen quittieren" ----

    private static ErrorRecord Resolve(TestEnvironment env, ErrorRecord error)
    {
        return env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, "Reader replaced").Value!;
    }

    [TestMethod]
    public void UT_DISMISS_01_Dismissing_hides_the_finished_errors_from_the_reporter_only()
    {
        var env = new TestEnvironment();
        var resolved = Resolve(env, env.Submit(TestEnvironment.Anna));
        var cancelled = env.Submit(TestEnvironment.Anna);
        _ = env.Errors.Cancel(TestEnvironment.Anna, cancelled.Id, cancelled.Version, "Pressed by mistake");
        var open = env.Submit(TestEnvironment.Anna);
        var acknowledged = env.Submit(TestEnvironment.Anna);
        var inHandling = env.SetLegacyStatus(acknowledged, ErrorStatus.Acknowledged); // an error of an older version that was acknowledged: still active
        var others = Resolve(env, env.Submit(TestEnvironment.Chris));

        var result = env.Errors.DismissMyErrors(TestEnvironment.Anna);

        Assert.IsTrue(result.Successful);
        Assert.AreEqual(2, result.Value, "the resolved and the cancelled error");
        CollectionAssert.AreEquivalent(new[] { open.Id, acknowledged.Id }, env.Errors.GetMyErrors(TestEnvironment.Anna).Value!.Select(e => e.Id).ToArray(), "errors in handling stay on the page of the reporter");
        CollectionAssert.AreEquivalent(new[] { open.Id, acknowledged.Id }, env.MyErrors.GetErrorsOf(TestEnvironment.Anna).Select(e => e.Id).ToArray());
        Assert.AreEqual(others.Id, env.Errors.GetMyErrors(TestEnvironment.Chris).Value![0].Id, "the errors of another reporter are not touched");

        Assert.IsTrue(env.Index.TryGet(resolved.Id, out var stillThere), "managers and technicians still see it");
        Assert.AreEqual(ErrorStatus.Resolved, stillThere.Status, "the status does not change");
        Assert.AreEqual(resolved.Version, stillThere.Version, "no change of the handling");
        Assert.AreEqual(resolved.Events.Count, stillThere.Events.Count, "no history entry");
        Assert.IsTrue(env.Index.TryGet(acknowledged.Id, out var untouched));
        Assert.AreEqual(0, untouched.ReporterDismissedAt);
        Assert.AreEqual(inHandling.Version, untouched.Version);
        Assert.IsTrue(env.Errors.GetDetail(TestEnvironment.Ben, resolved.Id).Successful);
        Assert.IsTrue(env.Errors.GetDetail(TestEnvironment.Anna, resolved.Id).Successful, "the reporter can still open it, e.g. from a notification");
    }

    [TestMethod]
    public void UT_DISMISS_02_Nobody_is_notified_and_the_error_is_written_to_the_store()
    {
        var env = new TestEnvironment();
        var error = Resolve(env, env.Submit(TestEnvironment.Anna));
        var before = env.Observer.Changes.Count;

        _ = env.Errors.DismissMyErrors(TestEnvironment.Anna);

        Assert.AreEqual(before + 1, env.Observer.Changes.Count);
        Assert.AreEqual(ErrorChangeType.ReporterDismissed, env.Observer.Changes.Last().Type);
        Assert.AreEqual(0, Emt_Server.Notifications.NotificationRecipients.Resolve(env.Observer.Changes.Last().Error, ErrorChangeType.ReporterDismissed, env.Permissions.HasPermission, () => []).Count);
        Assert.IsTrue(env.Store.Records[error.Id].ReporterDismissedAt > 0, "the dismissal survives a restart");
    }

    [TestMethod]
    public void UT_DISMISS_03_Only_somebody_who_may_report_can_dismiss_and_a_second_call_dismisses_nothing()
    {
        var env = new TestEnvironment();
        _ = Resolve(env, env.Submit(TestEnvironment.Anna));

        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.DismissMyErrors(TestEnvironment.Ben).Reason);
        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.DismissMyErrors(TestEnvironment.Dora).Reason);
        Assert.AreEqual(1, env.Errors.DismissMyErrors(TestEnvironment.Anna).Value);
        Assert.AreEqual(0, env.Errors.DismissMyErrors(TestEnvironment.Anna).Value);
    }

    // ---- the remark of the technician ("Anmerkung") ----

    [TestMethod]
    public void UT_NOTE_01_The_remark_of_the_handling_side_is_the_text_of_the_resolve_and_a_column_of_the_table()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        Assert.AreEqual("-", MyErrorsTables.ToRow(error)[MyErrorsTables.NOTE], "no remark yet");

        var resolved = env.Errors.Resolve(TestEnvironment.Ben, error.Id, error.Version, "Reader replaced").Value!;
        Assert.AreEqual("Reader replaced", MyErrorsTables.ToRow(resolved)[MyErrorsTables.NOTE]);
    }

    [TestMethod]
    public void UT_NOTE_02_What_the_reporter_wrote_when_cancelling_is_no_remark()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);

        var cancelled = env.Errors.Cancel(TestEnvironment.Anna, error.Id, error.Version, "Pressed by mistake").Value!;

        Assert.AreEqual(string.Empty, cancelled.GetLatestNote());
    }

    [TestMethod]
    public void UT_MY_04_My_errors_keep_the_set_of_errors_and_carry_the_button_state_and_the_ticket_status()
    {
        var env = new TestEnvironment();
        var reported = env.Submit(TestEnvironment.Anna);
        var withTicket = env.Submit(TestEnvironment.Anna);
        var inProgress = env.Submit(TestEnvironment.Anna);
        var ended = env.Submit(TestEnvironment.Anna);
        var ticketA = Guid.NewGuid();
        var ticketB = Guid.NewGuid();
        Assert.IsTrue(env.Errors.ApplyTicket(withTicket.Id, new TicketSnapshot(ticketA, "TI00000001", TicketStatuses.OPEN, null, false)));
        Assert.IsTrue(env.Errors.ApplyTicket(inProgress.Id, new TicketSnapshot(ticketB, "TI00000002", TicketStatuses.OPEN, null, false)));
        env.TicketStatuses[ticketA] = TicketStatuses.OPEN;
        env.TicketStatuses[ticketB] = TicketStatuses.IN_PROGRESS;
        Assert.IsTrue(env.Errors.Cancel(TestEnvironment.Anna, ended.Id, ended.Version, null).Successful);
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        handler.RegisterHandlers();

        var context = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.GET_MY_ERRORS] = "token",
        });
        handler.HandleMessage(context);
        var errors = ((JArray)((JObject)context.ResponseQueue.Single()[0])["Errors"]!).Cast<JObject>().ToDictionary(e => e.Value<string>("ErrorId")!);

        Assert.AreEqual(4, errors.Count, "the set is as before: the ended error is still returned (30 days)");
        Assert.AreEqual("REPORTED", errors[reported.Id.ToString()].Value<string>("ButtonState"));
        Assert.AreEqual(string.Empty, errors[reported.Id.ToString()].Value<string>("TicketStatus"));
        Assert.AreEqual("TICKET_CREATED", errors[withTicket.Id.ToString()].Value<string>("ButtonState"));
        Assert.AreEqual("Open", errors[withTicket.Id.ToString()].Value<string>("TicketStatus"));
        Assert.AreEqual("IN_PROGRESS", errors[inProgress.Id.ToString()].Value<string>("ButtonState"));
        Assert.AreEqual("InProgress", errors[inProgress.Id.ToString()].Value<string>("TicketStatus"));
        Assert.AreEqual(string.Empty, errors[ended.Id.ToString()].Value<string>("ButtonState"), "an ended error has no button");
        Assert.IsNotNull(errors[reported.Id.ToString()]["AssigneeName"], "the fields of the contract stay");
    }

    [TestMethod]
    public void UT_MY_05_The_button_state_of_a_ticket_that_is_done_but_not_yet_applied_is_ticket_created_and_of_an_error_of_an_older_version_follows_its_ticket()
    {
        var env = new TestEnvironment();
        var done = env.Submit(TestEnvironment.Anna);
        var legacy = env.Submit(TestEnvironment.Anna);
        var ticketA = Guid.NewGuid();
        var ticketB = Guid.NewGuid();
        Assert.IsTrue(env.Errors.ApplyTicket(done.Id, new TicketSnapshot(ticketA, "TI00000001", TicketStatuses.OPEN, null, false)));
        Assert.IsTrue(env.Errors.ApplyTicket(legacy.Id, new TicketSnapshot(ticketB, "TI00000002", TicketStatuses.OPEN, null, false)));
        env.TicketStatuses[ticketA] = TicketStatuses.DONE;
        env.TicketStatuses[ticketB] = TicketStatuses.IN_PROGRESS;
        Assert.IsTrue(env.Index.TryGet(legacy.Id, out var current));
        var old = env.SetLegacyStatus(current, ErrorStatus.InProgress); // AC-13: an error of an older version in progress, with a ticket that is in progress

        Assert.AreEqual("TICKET_CREATED", env.Errors.ToSummaryJson(env.Index.TryGet(done.Id, out var doneNow) ? doneNow : done).Value<string>("ButtonState"), "Done is temporary until the error is resolved");
        Assert.AreEqual("IN_PROGRESS", env.Errors.ToSummaryJson(old).Value<string>("ButtonState"));
        Assert.AreEqual("InProgress", env.Errors.ToSummaryJson(old).Value<string>("TicketStatus"));
    }
}
