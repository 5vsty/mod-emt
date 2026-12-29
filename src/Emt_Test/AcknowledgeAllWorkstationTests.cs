using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>FEATURE-2026-009 (FR-04, AC-07…AC-10): "Acknowledge all" closes only the errors the user reported at the workstation the user is at now.</summary>
[TestClass]
public class AcknowledgeAllWorkstationTests
{
    private static readonly Guid Anna = ReportFilterEnvironment.Anna;

    private static ErrorRecord Reload(ReportFilterEnvironment env, Guid errorId)
    {
        Assert.IsTrue(env.Emt.Index.TryGet(errorId, out var error));
        return error;
    }

    private static ErrorRecord Submit(ReportFilterEnvironment env, Guid user, Guid code)
    {
        var result = env.Submit(user, code);
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Error;
    }

    private static void AssertUntouched(ReportFilterEnvironment env, ErrorRecord error)
    {
        var stored = Reload(env, error.Id);
        Assert.AreEqual(ErrorStatus.New, stored.Status);
        Assert.AreEqual(error.Version, stored.Version);
    }

    private static void Move(ReportFilterEnvironment env, WorkstationRecordPair pair)
    {
        _ = env.UpdateWorkstation(pair.From, new WorkstationInput { CurrentUserSent = true, CurrentUserId = null });
        _ = env.UpdateWorkstation(pair.To, new WorkstationInput { CurrentUserSent = true, CurrentUserId = Anna });
    }

    private sealed record WorkstationRecordPair(WorkstationRecord From, WorkstationRecord To);

    /// <summary>Anna reported one error at WS-B, moved to WS-A and reported two there.</summary>
    private static ReportFilterEnvironment CreateEnv(out WorkstationRecordPair backToB, out ErrorRecord atB, out ErrorRecord[] atA)
    {
        var env = new ReportFilterEnvironment();
        var wsB = env.CreateWorkstation("WS-B", Anna, env.Net);
        var wsA = env.CreateWorkstation("WS-A", null, env.Scan, env.Prn);
        atB = Submit(env, Anna, env.Net);
        Move(env, new WorkstationRecordPair(wsB, wsA));
        atA = [Submit(env, Anna, env.Scan), Submit(env, Anna, env.Prn)];
        Assert.AreEqual(wsB.Id, atB.WorkstationId);
        Assert.IsTrue(atA.All(error => error.WorkstationId == wsA.Id));
        backToB = new WorkstationRecordPair(wsA, wsB);
        return env;
    }

    private static JObject Request(string? workstationId)
    {
        var request = new JObject { ["ID"] = Constants.Frontend.EMT_GUID, [Constants.Frontend.Requests.ACKNOWLEDGE_ALL_ERRORS] = "t1" };
        if (workstationId is not null)
        {
            request["WorkstationId"] = workstationId;
        }

        return request;
    }

    [TestMethod]
    public void UT_ACKW_01_Only_the_errors_of_the_current_workstation_are_closed()
    {
        var env = CreateEnv(out var pair, out var atB, out var atA);

        var result = env.Emt.Errors.AcknowledgeAll(Anna, pair.From.Id);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(2, result.Value!.Closed);
        Assert.IsTrue(atA.All(error => Reload(env, error.Id).Status == ErrorStatus.Cancelled));
        AssertUntouched(env, atB);
    }

    [TestMethod]
    public void UT_ACKW_02_An_error_with_a_ticket_at_another_workstation_is_not_counted_as_kept()
    {
        var env = CreateEnv(out _, out var atB, out _);
        Assert.IsTrue(env.Emt.Errors.ApplyTicket(atB.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000001", TicketStatuses.OPEN, null, false)));

        var result = env.Emt.Errors.AcknowledgeAll(Anna);

        Assert.AreEqual(2, result.Value!.Closed);
        Assert.AreEqual(0, result.Value.KeptWithTicket);
    }

    [TestMethod]
    public void UT_ACKW_03_An_error_without_a_workstation_stays_while_the_user_is_at_one()
    {
        var env = new ReportFilterEnvironment();
        var nowhere = Submit(env, Anna, env.Scan);
        Assert.IsNull(nowhere.WorkstationId);
        _ = env.CreateWorkstation("WS-A", Anna, env.Scan);

        var result = env.Emt.Errors.AcknowledgeAll(Anna);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(0, result.Value!.Closed);
        AssertUntouched(env, nowhere);
    }

    [TestMethod]
    public void UT_ACKW_04_A_user_at_no_workstation_closes_only_the_errors_without_a_workstation()
    {
        var env = CreateEnv(out var pair, out var atB, out var atA);
        _ = env.UpdateWorkstation(pair.From, new WorkstationInput { CurrentUserSent = true, CurrentUserId = null });
        var nowhere = Submit(env, Anna, env.Scan);

        var result = env.Emt.Errors.AcknowledgeAll(Anna, Guid.Empty);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(1, result.Value!.Closed);
        Assert.AreEqual(ErrorStatus.Cancelled, Reload(env, nowhere.Id).Status);
        AssertUntouched(env, atB);
        AssertUntouched(env, atA[0]);
        AssertUntouched(env, atA[1]);
    }

    [TestMethod]
    public void UT_ACKW_05_When_the_workstation_changed_since_the_page_showed_it_nothing_is_closed()
    {
        var env = CreateEnv(out var pair, out var atB, out var atA);
        Move(env, pair);

        var changed = env.Send(Anna, Request(pair.From.Id.ToString()));
        var none = env.Send(Anna, Request(string.Empty));

        foreach (var reply in new[] { changed, none })
        {
            Assert.AreEqual(false, reply["Successful"]?.Value<bool>());
            Assert.AreEqual(Reasons.CONFLICT, reply["Reason"]?.Value<string>());
        }

        AssertUntouched(env, atB);
        AssertUntouched(env, atA[0]);
        AssertUntouched(env, atA[1]);
    }

    [TestMethod]
    public void UT_ACKW_06_When_the_workstations_are_not_available_nothing_is_closed()
    {
        var env = CreateEnv(out _, out var atB, out var atA);
        env.Emt.Errors.UseReportCodeScope(new UnavailableReportScope());

        Assert.AreEqual(Reasons.UNAVAILABLE, env.Emt.Errors.AcknowledgeAll(Anna).Reason);

        AssertUntouched(env, atB);
        AssertUntouched(env, atA[0]);
        AssertUntouched(env, atA[1]);
    }

    [TestMethod]
    public void UT_ACKW_07_A_request_without_the_workstation_uses_the_current_one()
    {
        var env = CreateEnv(out _, out var atB, out _);

        var reply = env.Send(Anna, Request(null));

        Assert.AreEqual(true, reply["Successful"]?.Value<bool>());
        Assert.AreEqual(2, reply["Closed"]?.Value<int>());
        AssertUntouched(env, atB);
    }

    [TestMethod]
    public void UT_ACKW_08_A_workstation_that_is_no_id_is_rejected()
    {
        var env = CreateEnv(out _, out _, out var atA);

        var reply = env.Send(Anna, Request("WS-A"));

        Assert.AreEqual(false, reply["Successful"]?.Value<bool>());
        AssertUntouched(env, atA[0]);
    }

    [TestMethod]
    public void UT_ACKW_09_Errors_of_another_user_at_the_same_workstation_are_not_touched()
    {
        var env = new ReportFilterEnvironment();
        var wsA = env.CreateWorkstation("WS-A", ReportFilterEnvironment.Ben, env.Scan, env.Prn);
        var ofBen = Submit(env, ReportFilterEnvironment.Ben, env.Scan);
        _ = env.UpdateWorkstation(wsA, new WorkstationInput { CurrentUserSent = true, CurrentUserId = Anna });
        _ = Submit(env, Anna, env.Prn);

        var result = env.Emt.Errors.AcknowledgeAll(Anna);

        Assert.AreEqual(1, result.Value!.Closed);
        AssertUntouched(env, ofBen);
    }
}
