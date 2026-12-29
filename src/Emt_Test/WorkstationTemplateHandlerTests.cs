using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;
using Responses = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Responses;
using T = FSDEV.MOD.Emt.Emt_Test.WorkstationTemplateServiceTests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// FEATURE-2026-007: the template messages through the workstation handler (07 §2; UT-HND-01…03 of 08): the permissions, the payload and
/// the names of the JSON fields the frontend reads.
/// </summary>
[TestClass]
public class WorkstationTemplateHandlerTests
{
    private static JArray Ids(params Guid[] ids) => new(ids.Select(id => id.ToString()));

    private static JObject CreateTemplate(Env env, Guid user, string token, string name, params Guid[] codes) =>
        env.SendSingle(user, Env.Request(Requests.CREATE_TEMPLATE, token, (Fields.NAME, name), (Fields.ERROR_CODE_IDS, Ids(codes))));

    private static JObject UpdateTemplate(Env env, Guid user, Guid templateId, params (string Key, JToken? Value)[] fields) =>
        env.SendSingle(user, Env.Request(Requests.UPDATE_TEMPLATE, Guid.NewGuid().ToString(), [(Fields.TEMPLATE_ID, templateId.ToString()), .. fields]));

    private static JObject DeleteTemplate(Env env, Guid user, Guid templateId) =>
        env.SendSingle(user, Env.Request(Requests.DELETE_TEMPLATE, Guid.NewGuid().ToString(), (Fields.TEMPLATE_ID, templateId.ToString())));

    private static string? ReasonOf(JObject response) => response["Successful"]!.Value<bool>() ? null : response["Reason"]!.Value<string>();

    private static void AssertInvalidPayload(JObject response, string field)
    {
        Assert.AreEqual(Reasons.VALIDATION_FAILED, ReasonOf(response), response.ToString());
        Assert.AreEqual(field, response["ValidationErrors"]![0]!["Field"]!.Value<string>());
        Assert.AreEqual(ValidationKeys.INVALID, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
    }

    private static string[] KeysOf(JToken token) => ((JObject)token).Properties().Select(property => property.Name).ToArray();

    [TestMethod]
    public void UT_HND_01_Reading_needs_Read_creating_needs_Create_or_Edit_changing_and_deleting_need_Edit()
    {
        var env = T.CreateEnv();
        var template = T.CreateTemplate(env, "Kho", T.A);

        foreach (var (user, allowed) in new[] { (Env.View1, true), (Env.Cr1, true), (Env.Ed1, true), (Env.Op1, false), (Env.Ne1, false) })
        {
            Assert.AreEqual(allowed ? null : Reasons.FORBIDDEN, ReasonOf(env.SendSingle(user, Env.Request(Requests.GET_TEMPLATES, "l1"))), $"list {user}");
        }

        var number = 0;
        foreach (var (user, allowed) in new[] { (Env.Mgr1, true), (Env.Cr1, true), (Env.Ed1, true), (Env.View1, false), (Env.De1, false), (Env.Ne1, false), (Env.Op1, false) })
        {
            Assert.AreEqual(allowed ? null : Reasons.FORBIDDEN, ReasonOf(CreateTemplate(env, user, $"c{number}", $"T{number++}", T.B)), $"create {user}");
        }

        foreach (var user in new[] { Env.View1, Env.Cr1, Env.De1, Env.Ne1, Env.Op1 })
        {
            Assert.AreEqual(Reasons.FORBIDDEN, ReasonOf(UpdateTemplate(env, user, template.Id, (Fields.NAME, "x"))), $"update {user}");
            Assert.AreEqual(Reasons.FORBIDDEN, ReasonOf(DeleteTemplate(env, user, template.Id)), $"delete {user}");
        }

        Assert.AreEqual("Kho", env.Templates.GetName(template.Id), "nothing changed");
        Assert.IsNull(ReasonOf(UpdateTemplate(env, Env.Ed1, template.Id, (Fields.NAME, "Kho 2"))));
        Assert.IsNull(ReasonOf(DeleteTemplate(env, Env.Ed1, template.Id)));
        Assert.AreEqual(Reasons.NOT_FOUND, ReasonOf(DeleteTemplate(env, Env.Mgr1, template.Id)));
    }

    [TestMethod]
    public void UT_HND_02_Payload_types_are_checked_and_the_responses_have_the_fields_of_the_contract()
    {
        var env = T.CreateEnv();

        // workstation create / update: Type and TemplateId of the wrong type
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-0001"), (Fields.TYPE, 5))), Fields.TYPE);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c2", (Fields.CODE, "WS-0001"), (Fields.TEMPLATE_ID, "not an id"))), Fields.TEMPLATE_ID);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c3", (Fields.CODE, "WS-0001"), (Fields.TEMPLATE_ID, 7))), Fields.TEMPLATE_ID);
        var workstation = env.Create("WS-0002");
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u1", (Fields.WORKSTATION_ID, workstation.Id.ToString()), (Fields.EXPECTED_VERSION, 1), (Fields.TYPE, true))), Fields.TYPE);

        // templates
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE_TEMPLATE, "t1", (Fields.NAME, 5), (Fields.ERROR_CODE_IDS, Ids(T.A)))), Fields.NAME);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE_TEMPLATE, "t2", (Fields.NAME, "Kho"), (Fields.ERROR_CODE_IDS, "x"))), Fields.ERROR_CODE_IDS);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE_TEMPLATE, 3, (Fields.NAME, "Kho"), (Fields.ERROR_CODE_IDS, Ids(T.A)))), Requests.CREATE_TEMPLATE);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE_TEMPLATE, "t3", (Fields.NAME, "Kho"))), Fields.TEMPLATE_ID);
        AssertInvalidPayload(UpdateTemplate(env, Env.Mgr1, Guid.NewGuid()), Fields.NAME);
        AssertInvalidPayload(env.SendSingle(Env.Mgr1, Env.Request(Requests.DELETE_TEMPLATE, "t4", (Fields.TEMPLATE_ID, "x"))), Fields.TEMPLATE_ID);
        Assert.AreEqual(0, env.Templates.Count);

        var created = CreateTemplate(env, Env.Mgr1, "t5", "Kho", T.B, T.A);
        Assert.IsTrue(created["Successful"]!.Value<bool>(), created.ToString());
        CollectionAssert.AreEquivalent(new[] { "ID", Responses.CREATE_TEMPLATE, "Successful", "Template", "Duplicate" }, KeysOf(created));
        Assert.AreEqual(Constants.Frontend.EMT_GUID, created["ID"]!.Value<string>());
        Assert.AreEqual("t5", created[Responses.CREATE_TEMPLATE]!.Value<string>());
        Assert.IsFalse(created["Duplicate"]!.Value<bool>());
        var template = created["Template"]!;
        CollectionAssert.AreEquivalent(new[] { "TemplateId", "Name", "ErrorCodeIds", "WorkstationCount", "Version" }, KeysOf(template));
        Assert.AreEqual("Kho", template["Name"]!.Value<string>());
        CollectionAssert.AreEqual(new[] { T.B.ToString(), T.A.ToString() }, template["ErrorCodeIds"]!.Values<string>().ToArray());
        Assert.AreEqual(0, template["WorkstationCount"]!.Value<int>());
        Assert.AreEqual(1L, template["Version"]!.Value<long>());
        var templateId = Guid.Parse(template["TemplateId"]!.Value<string>()!);
        Assert.IsTrue(CreateTemplate(env, Env.Mgr1, "t5", "Kho", T.B, T.A)["Duplicate"]!.Value<bool>());

        var exists = CreateTemplate(env, Env.Mgr1, "t6", " kho ", T.C);
        Assert.AreEqual(Reasons.VALIDATION_FAILED, ReasonOf(exists));
        Assert.AreEqual(Fields.NAME, exists["ValidationErrors"]![0]!["Field"]!.Value<string>());
        Assert.AreEqual(WorkstationConstants.MessageKeys.TEMPLATE_NAME_EXISTS, exists["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());

        var linked = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c4", (Fields.CODE, "WS-0003"), (Fields.TEMPLATE_ID, templateId.ToString())));
        Assert.IsTrue(linked["Successful"]!.Value<bool>(), linked.ToString());

        var list = env.SendSingle(Env.View1, Env.Request(Requests.GET_TEMPLATES, "l1"));
        CollectionAssert.AreEquivalent(new[] { "ID", Responses.GET_TEMPLATES, "Successful", "Templates" }, KeysOf(list));
        Assert.AreEqual(1, list["Templates"]![0]!["WorkstationCount"]!.Value<int>());

        var updated = UpdateTemplate(env, Env.Ed1, templateId, (Fields.ERROR_CODE_IDS, Ids(T.A, T.C)));
        CollectionAssert.AreEquivalent(new[] { "ID", Responses.UPDATE_TEMPLATE, "Successful", "Template", "AffectedWorkstationIds" }, KeysOf(updated));
        CollectionAssert.AreEqual(new[] { linked["Workstation"]!["Id"]!.Value<string>() }, updated["AffectedWorkstationIds"]!.Values<string>().ToArray());
        Assert.AreEqual(2L, updated["Template"]!["Version"]!.Value<long>());

        var renamed = UpdateTemplate(env, Env.Ed1, templateId, (Fields.NAME, "Kho lạnh"));
        Assert.AreEqual(0, ((JArray)renamed["AffectedWorkstationIds"]!).Count, "a rename writes no workstation");

        var deleted = DeleteTemplate(env, Env.Ed1, templateId);
        CollectionAssert.AreEquivalent(new[] { "ID", Responses.DELETE_TEMPLATE, "Successful", "TemplateId", "AffectedWorkstationIds" }, KeysOf(deleted));
        Assert.AreEqual(templateId.ToString(), deleted["TemplateId"]!.Value<string>());
        Assert.AreEqual(1, ((JArray)deleted["AffectedWorkstationIds"]!).Count);
    }

    [TestMethod]
    public void UT_HND_03_Snapshot_detail_and_push_carry_type_and_template_and_a_rename_is_pushed_with_the_same_version()
    {
        var env = T.CreateEnv();
        var templateId = Guid.Parse(CreateTemplate(env, Env.Mgr1, "t1", "Đóng gói", T.A, T.B)["Template"]!["TemplateId"]!.Value<string>()!);
        var linked = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-0001"), (Fields.TEMPLATE_ID, templateId.ToString())));
        var linkedId = linked["Workstation"]!["Id"]!.Value<string>();
        _ = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c2", (Fields.CODE, "WS-0002"), (Fields.TYPE, WorkstationConstants.Types.INSTRUCTIONS)));
        var websocket = Guid.NewGuid();

        var snapshot = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s1"), websocket);

        var rows = ((JArray)snapshot["Workstations"]!).ToDictionary(row => row["Code"]!.Value<string>()!);
        Assert.AreEqual("EMT", rows["WS-0001"][Fields.TYPE]!.Value<string>());
        Assert.AreEqual(templateId.ToString(), rows["WS-0001"][Fields.TEMPLATE_ID]!.Value<string>());
        Assert.AreEqual("Đóng gói", rows["WS-0001"][Fields.TEMPLATE_NAME]!.Value<string>());
        Assert.AreEqual("Instructions", rows["WS-0002"][Fields.TYPE]!.Value<string>());
        Assert.AreEqual(JTokenType.Null, rows["WS-0002"][Fields.TEMPLATE_ID]!.Type, "null = no template");
        Assert.AreEqual(string.Empty, rows["WS-0002"][Fields.TEMPLATE_NAME]!.Value<string>());

        var detail = env.SendSingle(Env.View1, Env.Request(Requests.GET, linkedId!))["Workstation"]!;
        Assert.AreEqual("EMT", detail[Fields.TYPE]!.Value<string>());
        Assert.AreEqual(templateId.ToString(), detail[Fields.TEMPLATE_ID]!.Value<string>());
        Assert.AreEqual("Đóng gói", detail[Fields.TEMPLATE_NAME]!.Value<string>());

        var version = rows["WS-0001"]["Version"]!.Value<long>();
        Assert.IsTrue(UpdateTemplate(env, Env.Mgr1, templateId, (Fields.NAME, "Kho lạnh"))["Successful"]!.Value<bool>());

        var push = (JObject)env.Sender.Sent.Single(sent => sent.WebsocketId == websocket).Message.Single();
        Assert.AreEqual(linkedId, push[WorkstationConstants.Push.CHANGED]!.Value<string>());
        Assert.AreEqual("Updated", push["ChangeType"]!.Value<string>());
        Assert.AreEqual("Kho lạnh", push["Workstation"]![Fields.TEMPLATE_NAME]!.Value<string>());
        Assert.AreEqual(templateId.ToString(), push["Workstation"]![Fields.TEMPLATE_ID]!.Value<string>());
        Assert.AreEqual("EMT", push["Workstation"]![Fields.TYPE]!.Value<string>());
        Assert.AreEqual(version, push["Workstation"]!["Version"]!.Value<long>(), "not written, the same version");
    }
}
