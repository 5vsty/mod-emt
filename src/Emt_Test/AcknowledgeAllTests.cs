using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>FEATURE-2026-008 (1.3, OQ-1…OQ-3): "Acknowledge all" of the operator page cancels the active errors of the user without a ticket; errors with a ticket stay.</summary>
[TestClass]
public class AcknowledgeAllTests
{
    private static ErrorRecord Reload(TestEnvironment env, Guid errorId)
    {
        Assert.IsTrue(env.Index.TryGet(errorId, out var error));
        return error;
    }

    [TestMethod]
    public void UT_ACK_01_Active_errors_without_a_ticket_are_cancelled_errors_with_a_ticket_stay()
    {
        var env = new TestEnvironment();
        var first = env.Submit();
        var second = env.Submit();
        var withTicket = env.Submit();
        Assert.IsTrue(env.Errors.ApplyTicket(withTicket.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000001", TicketStatuses.OPEN, null, false)));
        var ticketVersion = Reload(env, withTicket.Id).Version;

        var result = env.Errors.AcknowledgeAll(TestEnvironment.Anna);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(2, result.Value!.Closed);
        Assert.AreEqual(1, result.Value.KeptWithTicket);
        foreach (var closed in new[] { first, second })
        {
            var stored = Reload(env, closed.Id);
            Assert.AreEqual(ErrorStatus.Cancelled, stored.Status);
            Assert.AreEqual(closed.Version + 1, stored.Version);
            Assert.IsTrue(stored.FinalizedAt > 0);
            Assert.AreEqual(ErrorService.ACKNOWLEDGE_ALL_TEXT, stored.Events[^1].Text, "the history tells why the error was closed");
        }

        var kept = Reload(env, withTicket.Id);
        Assert.AreEqual(ErrorStatus.New, kept.Status, "EMT never closes an error whose ticket is handled");
        Assert.AreEqual(ticketVersion, kept.Version);
        Assert.IsNotNull(kept.TicketGuid);
    }

    [TestMethod]
    public void UT_ACK_02_Errors_of_other_users_and_ended_errors_are_not_touched()
    {
        var env = new TestEnvironment();
        var ofChris = env.Submit(TestEnvironment.Chris);
        var resolved = env.Errors.Resolve(TestEnvironment.Ben, env.Submit().Id, 1, "done").Value!;

        var result = env.Errors.AcknowledgeAll(TestEnvironment.Anna);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(0, result.Value!.Closed);
        Assert.AreEqual(0, result.Value.KeptWithTicket);
        Assert.AreEqual(ErrorStatus.New, Reload(env, ofChris.Id).Status);
        var stillResolved = Reload(env, resolved.Id);
        Assert.AreEqual(ErrorStatus.Resolved, stillResolved.Status);
        Assert.AreEqual(resolved.Version, stillResolved.Version);
    }

    [TestMethod]
    public void UT_ACK_03_Only_a_user_who_may_report_errors_can_acknowledge_all()
    {
        var env = new TestEnvironment();
        var error = env.Submit();

        Assert.AreEqual(Reasons.FORBIDDEN, env.Errors.AcknowledgeAll(TestEnvironment.Dora).Reason);
        Assert.AreEqual(ErrorStatus.New, Reload(env, error.Id).Status);
    }

    [TestMethod]
    public void UT_ACK_04_A_failed_write_is_reported_and_the_error_stays_active()
    {
        var env = new TestEnvironment();
        var error = env.Submit();
        env.Store.FailWrites = true;

        var result = env.Errors.AcknowledgeAll(TestEnvironment.Anna);

        Assert.AreEqual(Reasons.UNAVAILABLE, result.Reason);
        Assert.AreEqual(ErrorStatus.New, Reload(env, error.Id).Status);
    }

    [TestMethod]
    public void UT_ACK_05_The_request_is_answered_with_the_counts()
    {
        var env = new TestEnvironment();
        _ = env.Submit();
        var handler = new Emt_Server.MessageHandler.MessageHandler(env.Errors, env.Admin, env.MyErrors);
        var token = Guid.NewGuid().ToString();
        var context = TestEnvironment.CreateContext(TestEnvironment.Anna, new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.ACKNOWLEDGE_ALL_ERRORS] = token,
        });
        handler.RegisterHandlers();
        handler.HandleMessage(context);

        var reply = (JObject)context.ResponseQueue.Single()[0];

        Assert.AreEqual(true, reply["Successful"]?.Value<bool>());
        Assert.AreEqual(1, reply["Closed"]?.Value<int>());
        Assert.AreEqual(0, reply["KeptWithTicket"]?.Value<int>());
        Assert.AreEqual(token, reply[Constants.Frontend.Responses.ACKNOWLEDGE_ALL_ERRORS]?.Value<string>(), "the token of the request");
    }
}
