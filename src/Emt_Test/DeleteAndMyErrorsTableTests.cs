using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class DeleteAndMyErrorsTableTests
{
    // ---- delete ----

    [TestMethod]
    public void UT_DEL_01_A_manager_deletes_an_error_from_ilp_and_the_index_and_the_observers_are_told()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);

        var result = env.Errors.Delete(TestEnvironment.Ben, error.Id);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.IsFalse(env.Index.TryGet(error.Id, out _));
        Assert.IsFalse(env.Store.Records.ContainsKey(error.Id));
        Assert.AreEqual(ErrorChangeType.Deleted, env.Observer.Changes.Last().Type);
        Assert.AreEqual(error.Id, env.Observer.Changes.Last().Error.Id);
    }

    [TestMethod]
    public void UT_DEL_02_Only_managers_may_delete_and_an_unknown_error_is_not_found()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);

        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.Delete(TestEnvironment.Anna, error.Id).Reason, "the reporter may not delete");
        Assert.IsTrue(env.Index.TryGet(error.Id, out _));
        Assert.AreEqual(Reasons.NOT_FOUND, env.Errors.Delete(TestEnvironment.Ben, Guid.NewGuid()).Reason);
    }

    [TestMethod]
    public void UT_DEL_03_A_failed_ilp_delete_keeps_the_error()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        env.Store.FailWrites = true;

        Assert.AreEqual(Reasons.UNAVAILABLE, env.Errors.Delete(TestEnvironment.Ben, error.Id).Reason);
        Assert.IsTrue(env.Index.TryGet(error.Id, out _));
    }

    // ---- my errors table ----

    [TestMethod]
    public void UT_MY_01_Every_user_has_an_own_stable_table_model_id()
    {
        Assert.AreEqual(MyErrorsTables.GetModelId(TestEnvironment.Anna), MyErrorsTables.GetModelId(TestEnvironment.Anna));
        Assert.AreNotEqual(MyErrorsTables.GetModelId(TestEnvironment.Anna), MyErrorsTables.GetModelId(TestEnvironment.Chris));
        Assert.AreNotEqual(Guid.Parse(Constants.Tables.ERROR_LIST), MyErrorsTables.GetModelId(TestEnvironment.Anna));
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
        var acknowledged = env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Acknowledge", error.Version, null).Value!;
        var started = env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "StartProgress", acknowledged.Version, null).Value!;
        return env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Resolve", started.Version, "Reader replaced").Value!;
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
        var inHandling = env.Errors.ChangeStatus(TestEnvironment.Ben, acknowledged.Id, "Acknowledge", acknowledged.Version, null).Value!;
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
    public void UT_NOTE_01_The_newest_remark_of_the_handling_side_is_a_column_of_the_table()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        Assert.AreEqual("-", ErrorListTable.ToRow(error)[ErrorListTable.NOTE], "no remark yet");

        _ = env.Errors.AddNote(TestEnvironment.Ben, error.Id, "Waiting for the part");
        env.Index.TryGet(error.Id, out var withNote);
        Assert.AreEqual("Waiting for the part", ErrorListTable.ToRow(withNote!)[ErrorListTable.NOTE]);

        var resolved = env.Errors.ChangeStatus(TestEnvironment.Ben, error.Id, "Resolve", withNote!.Version, "Reader replaced").Value!;
        Assert.AreEqual("Reader replaced", ErrorListTable.ToRow(resolved)[ErrorListTable.NOTE], "the text of the newest action wins");
    }

    [TestMethod]
    public void UT_NOTE_02_What_the_reporter_wrote_when_cancelling_is_no_remark()
    {
        var env = new TestEnvironment();
        var error = env.Submit(TestEnvironment.Anna);
        _ = env.Errors.AddNote(TestEnvironment.Ben, error.Id, "On my way");
        env.Index.TryGet(error.Id, out var current);

        var cancelled = env.Errors.Cancel(TestEnvironment.Anna, error.Id, current!.Version, "Pressed by mistake").Value!;

        Assert.AreEqual("On my way", cancelled.GetLatestNote());
    }
}
