using FSDEV.MOD.Emt.Emt.Workstations;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>The code of a new workstation comes from the IdManager series WS (the user does not type it); the name is free text.</summary>
[TestClass]
public class WorkstationCodeAndNameTests
{
    private static (Env Env, FakeCodeGenerator Generator) CreateEnv()
    {
        var env = new Env();
        var generator = new FakeCodeGenerator { Prefix = WorkstationConstants.CODE_PREFIX };
        env.CodeGenerator = generator;
        env.Build();
        return (env, generator);
    }

    private static JObject Create(Env env, string token, params (string Key, JToken? Value)[] fields) =>
        env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, token, fields));

    [TestMethod]
    public void UT_WSC_01_A_new_workstation_gets_the_next_code_of_the_IdManager_series_and_a_typed_code_is_ignored()
    {
        var (env, generator) = CreateEnv();

        var first = Create(env, "c1", (Fields.NAME, "Picking 1"));
        var second = Create(env, "c2", (Fields.CODE, "TYPED-01"), (Fields.NAME, "Picking 2"));

        Assert.IsTrue(first["Successful"]!.Value<bool>(), first.ToString());
        Assert.IsTrue(second["Successful"]!.Value<bool>(), second.ToString());
        Assert.AreEqual("WS10000001", first["Workstation"]![Fields.CODE]!.Value<string>());
        Assert.AreEqual("WS10000002", second["Workstation"]![Fields.CODE]!.Value<string>(), "the code of the request is not used");
        Assert.AreEqual("Picking 1", first["Workstation"]![Fields.NAME]!.Value<string>());
        Assert.AreEqual(2, generator.Asked);
    }

    [TestMethod]
    public void UT_WSC_02_Without_an_answer_of_the_IdManager_nothing_is_created_and_the_same_request_works_later()
    {
        var (env, generator) = CreateEnv();
        generator.Fail = true;

        var failed = Create(env, "c1", (Fields.NAME, "Picking 1"));
        Assert.AreEqual(Reasons.UNAVAILABLE, failed["Reason"]!.Value<string>());
        Assert.AreEqual(0, env.Store.Records.Count);

        generator.Fail = false;
        var again = Create(env, "c1", (Fields.NAME, "Picking 1"));
        var resent = Create(env, "c1", (Fields.NAME, "Picking 1"));
        Assert.IsTrue(again["Successful"]!.Value<bool>(), again.ToString());
        Assert.IsTrue(resent["Duplicate"]!.Value<bool>(), "the same token returns the workstation it created, no second code");
        Assert.AreEqual(1, env.Store.Records.Count);
        Assert.AreEqual(again["Workstation"]![Fields.CODE]!.Value<string>(), resent["Workstation"]![Fields.CODE]!.Value<string>());
    }

    [TestMethod]
    public void UT_WSC_03_Invalid_input_is_reported_before_a_code_is_drawn()
    {
        var (env, generator) = CreateEnv();

        var response = Create(env, "c1", (Fields.NAME, new string('n', WorkstationConstants.Limits.NAME_MAX_LENGTH + 1)));

        Assert.AreEqual(Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>());
        Assert.AreEqual(Keys.NAME_TOO_LONG, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
        Assert.AreEqual(0, generator.Asked, "no number of the series is used up");
    }

    [TestMethod]
    public void UT_WSN_01_The_name_is_saved_trimmed_kept_when_not_sent_and_limited_in_length()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        Assert.AreEqual(string.Empty, workstation.Name, "optional");

        var renamed = env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { Name = "  Picking station  " });
        Assert.IsTrue(renamed.Successful, renamed.Reason);
        Assert.AreEqual("Picking station", renamed.Value!.Name);

        var other = env.Service.Update(Env.Mgr1, "u2", workstation.Id, 2, new WorkstationInput { Description = "x" });
        Assert.AreEqual("Picking station", other.Value!.Name, "not sent = kept");

        var tooLong = env.Service.Update(Env.Mgr1, "u3", workstation.Id, 3, new WorkstationInput { Name = new string('n', WorkstationConstants.Limits.NAME_MAX_LENGTH + 1) });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, tooLong.Reason);
        Assert.AreEqual(Keys.NAME_TOO_LONG, tooLong.ValidationErrors.Single().MessageKey);

        var wrongType = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u4", ("WorkstationId", workstation.Id.ToString()), ("ExpectedVersion", 3), (Fields.NAME, 5)));
        Assert.AreEqual(Fields.NAME, wrongType["ValidationErrors"]![0]!["Field"]!.Value<string>());

        Assert.AreEqual("Picking station", env.SendSingle(Env.View1, Env.Request(Requests.GET, workstation.Id.ToString()))["Workstation"]![Fields.NAME]!.Value<string>());
    }
}
