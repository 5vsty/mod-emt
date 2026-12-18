using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;
using Types = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Types;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// FEATURE-2026-007: the type of a workstation (05 ADR-01, ADR-05; UT-TYP-01…05 of 08, UT-TYP-06 is in <see cref="WorkstationAccountTests"/>).
/// The type is chosen when the workstation is created and never changes; only a workstation of type EMT has error codes, a template and an
/// account.
/// </summary>
[TestClass]
public class WorkstationTypeTests
{
    private static readonly Guid CodeA = Guid.Parse("e0000000-0000-0000-0000-00000000000a");

    private static Env CreateEnv()
    {
        var env = new Env();
        env.CatalogStorage.Codes[CodeA] = new ErrorCode { Id = CodeA, Code = "E-001", Title = "Printer jam", Active = true };
        env.Build();
        return env;
    }

    private static void AssertRejected<T>(WorkstationOperationResult<T> result, string field, string key)
    {
        Assert.AreEqual(Reasons.VALIDATION_FAILED, result.Reason);
        Assert.AreEqual(1, result.ValidationErrors.Count, string.Join(", ", result.ValidationErrors));
        Assert.AreEqual(field, result.ValidationErrors[0].Field);
        Assert.AreEqual(key, result.ValidationErrors[0].MessageKey);
    }

    private static WorkstationInput Typed(string code, string? type) => new() { Code = code, TypeSent = true, Type = type };

    [TestMethod]
    public void UT_TYP_01_A_workstation_created_without_type_is_EMT_and_every_seed_type_is_stored()
    {
        var env = CreateEnv();

        // a frontend from before the type sends none
        var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c0", (Fields.CODE, "WS-0001"), (Fields.NAME, "Pack")));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual(Types.EMT, response["Workstation"]![Fields.TYPE]!.Value<string>());
        var id = Guid.Parse(response["Workstation"]!["Id"]!.Value<string>()!);
        Assert.AreEqual(Types.EMT, env.Store.Records[id].Type);
        Assert.AreEqual(Types.EMT, ((StringState)WorkstationIlpMapper.ToIlpState(env.Store.Records[id])[new StringState("Type")]).Value, "written to ILP");
        var snapshot = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s1"));
        Assert.AreEqual(Types.EMT, snapshot["Workstations"]![0]![Fields.TYPE]!.Value<string>());

        var number = 2;
        foreach (var type in Types.ALL)
        {
            var created = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, $"c{number}", (Fields.CODE, $"WS-000{number++}"), (Fields.TYPE, type)));
            Assert.IsTrue(created["Successful"]!.Value<bool>(), created.ToString());
            Assert.AreEqual(type, created["Workstation"]![Fields.TYPE]!.Value<string>());
            env.Build();
            var reloaded = env.Service.Get(Env.View1, Guid.Parse(created["Workstation"]!["Id"]!.Value<string>()!)).Value!;
            Assert.AreEqual(type, reloaded.Type, "kept after a restart");
        }
    }

    [TestMethod]
    public void UT_TYP_02_A_type_sent_empty_is_required_and_creates_nothing_nor_draws_a_code()
    {
        var env = CreateEnv();
        var generator = new FakeCodeGenerator { Prefix = WorkstationConstants.CODE_PREFIX };
        env.CodeGenerator = generator;
        env.Build();

        foreach (var type in new[] { null, string.Empty, "   " })
        {
            AssertRejected(env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(), Typed("WS-0001", type)), Fields.TYPE, Keys.TYPE_REQUIRED);
        }

        var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.TYPE, null)));
        Assert.AreEqual(Keys.TYPE_REQUIRED, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>(), "null through the handler as well");

        Assert.AreEqual(0, env.Index.Count, "nothing created");
        Assert.AreEqual(0, env.Store.Writes, "nothing written");
        Assert.AreEqual(0, generator.Asked, "no code of the IdManager used up");
    }

    [TestMethod]
    public void UT_TYP_03_An_unknown_type_is_invalid_and_the_list_of_types_is_fixed()
    {
        var env = CreateEnv();

        CollectionAssert.AreEqual(new[] { "EMT", "Instructions", "DeviceManager", "Notifications" }, Types.ALL.ToArray(), "the same list as WORKSTATION_TYPES of vis-emt (R-05)");
        Assert.AreEqual(Types.EMT, Types.DEFAULT);

        foreach (var type in new[] { "Foo", "emt", "Picking" })
        {
            AssertRejected(env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(), Typed("WS-0001", type)), Fields.TYPE, Keys.TYPE_INVALID);
        }

        Assert.AreEqual(0, env.Index.Count);
    }

    [TestMethod]
    public void UT_TYP_04_The_type_cannot_change_and_an_update_without_type_keeps_it()
    {
        var env = CreateEnv();
        var created = env.Service.Create(Env.Mgr1, "c1", Typed("WS-0001", Types.INSTRUCTIONS)).Value!.Workstation;

        AssertRejected(env.Service.Update(Env.Mgr1, "u1", created.Id, created.Version, new WorkstationInput { Type = Types.EMT, TypeSent = true, Description = "x" }), Fields.TYPE, Keys.TYPE_IMMUTABLE);
        var unchanged = env.Service.Get(Env.View1, created.Id).Value!;
        Assert.AreEqual(Types.INSTRUCTIONS, unchanged.Type);
        Assert.AreEqual(created.Version, unchanged.Version, "nothing written");
        Assert.AreEqual(created.Description, unchanged.Description);

        var same = env.Service.Update(Env.Mgr1, "u2", created.Id, created.Version, new WorkstationInput { Type = Types.INSTRUCTIONS, TypeSent = true, Description = "same type" });
        Assert.IsTrue(same.Successful, same.Reason);

        var without = env.SendSingle(Env.Ed1, Env.Request(Requests.UPDATE, "u3", (Fields.WORKSTATION_ID, created.Id.ToString()), (Fields.EXPECTED_VERSION, same.Value!.Version), (Fields.NAME, "Station A")));
        Assert.IsTrue(without["Successful"]!.Value<bool>(), without.ToString());
        Assert.AreEqual(Types.INSTRUCTIONS, without["Workstation"]![Fields.TYPE]!.Value<string>(), "not sent = kept");
    }

    [TestMethod]
    public void UT_TYP_05_Only_a_workstation_of_type_EMT_has_error_codes_a_template_and_an_account()
    {
        var env = CreateEnv();
        var template = env.Service.CreateTemplate(Env.Mgr1, "t1", "Pack", [CodeA]).Value!.Template;

        AssertRejected(env.Service.Create(Env.Mgr1, "c1", Typed("WS-0001", Types.INSTRUCTIONS) with { ErrorCodeIds = [CodeA] }), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_NOT_ALLOWED);
        AssertRejected(env.Service.Create(Env.Mgr1, "c2", Typed("WS-0001", Types.DEVICE_MANAGER) with { TemplateSent = true, TemplateId = template.Id }), Fields.TEMPLATE_ID, Keys.TEMPLATE_NOT_ALLOWED);
        AssertRejected(env.Service.Create(Env.Mgr1, "c3", Typed("WS-0001", Types.NOTIFICATIONS) with { CurrentUserSent = true, CurrentUserId = Env.View1 }), Fields.CURRENT_USER_ID, Keys.ACCOUNT_NOT_ALLOWED);
        Assert.AreEqual(0, env.Index.Count);

        // what the window sends for such a type: no codes, no template
        var created = env.Service.Create(Env.Mgr1, "c4", Typed("WS-0001", Types.INSTRUCTIONS) with { ErrorCodeIds = [], TemplateSent = true, TemplateId = null });
        Assert.IsTrue(created.Successful, created.Reason);
        var workstation = created.Value!.Workstation;
        Assert.AreEqual(0, workstation.ErrorCodeIds.Count);
        Assert.IsNull(workstation.TemplateId);
        Assert.IsNull(workstation.CurrentUserId);

        AssertRejected(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { ErrorCodeIds = [CodeA] }), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_NOT_ALLOWED);
        AssertRejected(env.Service.Update(Env.Mgr1, "u2", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = template.Id }), Fields.TEMPLATE_ID, Keys.TEMPLATE_NOT_ALLOWED);
        var updated = env.Service.Update(Env.Mgr1, "u3", workstation.Id, 1, new WorkstationInput { Name = "Station A", ErrorCodeIds = [], TemplateSent = true, TemplateId = null });
        Assert.IsTrue(updated.Successful, updated.Reason);
        Assert.AreEqual(0, env.Index.CountLinkedTo(template.Id));
    }
}
