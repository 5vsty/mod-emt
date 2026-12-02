using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// The error codes and the current user of a workstation, the choices of the window (funcGetWorkstationOptions) and the user names of
/// the audit, which are looked up when the detail is read.
/// </summary>
[TestClass]
public class WorkstationAssignmentTests
{
    private static readonly Guid CodeA = Guid.Parse("e0000000-0000-0000-0000-00000000000a");
    private static readonly Guid CodeB = Guid.Parse("e0000000-0000-0000-0000-00000000000b");
    private static readonly Guid CodeOff = Guid.Parse("e0000000-0000-0000-0000-0000000000ff");

    /// <summary>A site with two active codes and one inactive code.</summary>
    private static Env CreateEnv()
    {
        var env = new Env();
        env.CatalogStorage.Codes[CodeA] = new ErrorCode { Id = CodeA, Code = "E-001", Title = "Printer jam", Active = true };
        env.CatalogStorage.Codes[CodeB] = new ErrorCode { Id = CodeB, Code = "E-002", Title = "Scanner broken", Active = true };
        env.CatalogStorage.Codes[CodeOff] = new ErrorCode { Id = CodeOff, Code = "E-099", Title = "Old code", Active = false };
        env.Build();
        return env;
    }

    private static JObject Update(Env env, Guid user, WorkstationRecord workstation, params (string Key, JToken? Value)[] fields) =>
        env.SendSingle(user, Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(),
            [("WorkstationId", workstation.Id.ToString()), ("ExpectedVersion", env.Service.Get(Env.Mgr1, workstation.Id).Value!.Version), .. fields]));

    private static JArray Ids(params Guid[] ids) => new(ids.Select(id => id.ToString()));

    private static void AssertValidationKey(JObject response, string field, string key)
    {
        Assert.IsFalse(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual(Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>());
        var error = (JObject)response["ValidationErrors"]![0]!;
        Assert.AreEqual(field, error["Field"]!.Value<string>());
        Assert.AreEqual(key, error["MessageKey"]!.Value<string>());
    }

    [TestMethod]
    public void UT_WSA_01_Error_codes_and_the_current_user_are_saved_and_shown_in_the_detail()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-PICK-01");

        var response = Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(CodeA, CodeB, CodeA)), (Fields.CURRENT_USER_ID, Env.View1.ToString()));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        var detail = (JObject)response["Workstation"]!;
        CollectionAssert.AreEqual(new[] { CodeA.ToString(), CodeB.ToString() }, detail[Fields.ERROR_CODE_IDS]!.Values<string>().ToArray(), "duplicates are dropped");
        Assert.AreEqual(Env.View1.ToString(), detail[Fields.CURRENT_USER_ID]!.Value<string>());
        Assert.AreEqual("view1", detail[Fields.CURRENT_USER_NAME]!.Value<string>());

        var stored = env.Store.Records[workstation.Id];
        CollectionAssert.AreEqual(new[] { CodeA, CodeB }, stored.ErrorCodeIds);
        Assert.AreEqual(Env.View1, stored.CurrentUserId);
    }

    [TestMethod]
    public void UT_WSA_02_Fields_that_are_not_sent_keep_their_value_and_null_removes_the_user()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-PICK-01");
        Assert.IsTrue(Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(CodeA)), (Fields.CURRENT_USER_ID, Env.View1.ToString()))["Successful"]!.Value<bool>());

        var keep = Update(env, Env.Mgr1, workstation, ("Description", "only the description"));
        Assert.IsTrue(keep["Successful"]!.Value<bool>(), keep.ToString());
        CollectionAssert.AreEqual(new[] { CodeA }, env.Store.Records[workstation.Id].ErrorCodeIds);
        Assert.AreEqual(Env.View1, env.Store.Records[workstation.Id].CurrentUserId);

        var clear = Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, new JArray()), (Fields.CURRENT_USER_ID, null));
        Assert.IsTrue(clear["Successful"]!.Value<bool>(), clear.ToString());
        Assert.AreEqual(0, env.Store.Records[workstation.Id].ErrorCodeIds.Count);
        Assert.IsNull(env.Store.Records[workstation.Id].CurrentUserId);
        Assert.AreEqual(JTokenType.Null, clear["Workstation"]![Fields.CURRENT_USER_ID]!.Type);
        Assert.AreEqual(string.Empty, clear["Workstation"]![Fields.CURRENT_USER_NAME]!.Value<string>());

        Assert.IsTrue(Update(env, Env.Mgr1, workstation, (Fields.CURRENT_USER_ID, Env.View1.ToString()))["Successful"]!.Value<bool>());
        Assert.IsTrue(Update(env, Env.Mgr1, workstation, (Fields.CURRENT_USER_ID, ""))["Successful"]!.Value<bool>());
        Assert.IsNull(env.Store.Records[workstation.Id].CurrentUserId, "\"\" removes the user as well");
    }

    [TestMethod]
    public void UT_WSA_03_Only_active_codes_of_the_catalog_can_be_added_a_deactivated_one_is_kept()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-PICK-01");

        AssertValidationKey(Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(Guid.NewGuid()))), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        AssertValidationKey(Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(CodeOff))), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);

        Assert.IsTrue(Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(CodeA, CodeB)))["Successful"]!.Value<bool>());

        // CodeB is deactivated in the catalog afterwards: saving the workstation again keeps it
        env.CatalogStorage.Codes[CodeB].Active = false;
        env.Build();
        var again = Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(CodeA, CodeB)), ("Description", "x"));
        Assert.IsTrue(again["Successful"]!.Value<bool>(), again.ToString());
        CollectionAssert.AreEqual(new[] { CodeA, CodeB }, env.Store.Records[workstation.Id].ErrorCodeIds);
    }

    [TestMethod]
    public void UT_WSA_04_The_current_user_has_to_be_known_to_UserManager()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-PICK-01");

        AssertValidationKey(Update(env, Env.Mgr1, workstation, (Fields.CURRENT_USER_ID, Guid.NewGuid().ToString())), Fields.CURRENT_USER_ID, Keys.USER_UNKNOWN);

        var created = env.Service.Create(Env.Mgr1, "c-unknown", new WorkstationInput { Code = "WS-QC-03", CurrentUserSent = true, CurrentUserId = Guid.NewGuid() });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, created.Reason);

        var withUser = env.Service.Create(Env.Mgr1, "c-known", new WorkstationInput { Code = "WS-QC-04", ErrorCodeIds = [CodeA], CurrentUserSent = true, CurrentUserId = Env.Ed1 });
        Assert.IsTrue(withUser.Successful, withUser.Reason);
        Assert.AreEqual(Env.Ed1, withUser.Value!.Workstation.CurrentUserId);
        CollectionAssert.AreEqual(new[] { CodeA }, withUser.Value.Workstation.ErrorCodeIds);
    }

    [TestMethod]
    public void UT_WSA_05_Wrong_types_make_the_payload_invalid()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-PICK-01");

        foreach (var (field, value) in new (string, JToken)[]
        {
            (Fields.ERROR_CODE_IDS, "not an array"),
            (Fields.ERROR_CODE_IDS, new JArray("no-guid")),
            (Fields.ERROR_CODE_IDS, new JArray(1)),
            (Fields.CURRENT_USER_ID, 5),
            (Fields.CURRENT_USER_ID, "no-guid"),
        })
        {
            var response = Update(env, Env.Mgr1, workstation, (field, value));
            AssertValidationKey(response, field, FSDEV.MOD.Emt.Emt.Validation.ValidationKeys.INVALID);
        }
    }

    [TestMethod]
    public void UT_WSA_06_The_options_need_Read_and_list_every_code_and_every_user()
    {
        var env = CreateEnv();

        var response = env.SendSingle(Env.View1, Env.Request(Requests.GET_OPTIONS, "o1"));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual("o1", response[WorkstationConstants.Responses.GET_OPTIONS]!.Value<string>());
        var codes = ((JArray)response["ErrorCodes"]!).Cast<JObject>().ToDictionary(code => code["ErrorCodeId"]!.Value<string>()!);
        Assert.IsTrue(codes[CodeA.ToString()]["Active"]!.Value<bool>());
        Assert.AreEqual("E-001", codes[CodeA.ToString()]["Code"]!.Value<string>());
        Assert.AreEqual("Printer jam", codes[CodeA.ToString()]["Title"]!.Value<string>());
        Assert.IsFalse(codes[CodeOff.ToString()]["Active"]!.Value<bool>(), "inactive codes are listed, flagged");

        var users = ((JArray)response["Users"]!).Cast<JObject>().Select(user => user["DisplayName"]!.Value<string>()).ToList();
        Assert.AreEqual(env.Source.Users.Count, users.Count);
        CollectionAssert.AreEqual(users.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToList(), users, "sorted by name");

        var denied = env.SendSingle(Env.Op1, Env.Request(Requests.GET_OPTIONS, "o2"));
        Assert.AreEqual(Reasons.FORBIDDEN, denied["Reason"]!.Value<string>());
    }

    [TestMethod]
    public void UT_AUD_01_The_audit_shows_the_current_name_never_the_id()
    {
        var env = CreateEnv();

        // written by an older version while UserManager did not know mgr1: the id was stored as the name
        var record = env.Create("WS-PICK-01");
        var stored = env.Store.Records[record.Id];
        var legacy = new WorkstationRecord
        {
            Id = stored.Id, Code = stored.Code, CodeKey = stored.CodeKey, Active = stored.Active, Description = stored.Description,
            CreatedBy = Env.Mgr1, CreatedByName = Env.Mgr1.ToString(), CreatedAt = stored.CreatedAt,
            ChangedBy = Env.Mgr1, ChangedByName = Env.Mgr1.ToString(), ChangedAt = stored.ChangedAt,
            Version = stored.Version, CreateRequestId = stored.CreateRequestId, LastRequestId = stored.LastRequestId,
        };
        env.Store.Records[record.Id] = legacy;
        env.Build();

        var detail = env.SendSingle(Env.View1, Env.Request(Requests.GET, record.Id.ToString()))["Workstation"]!;
        Assert.AreEqual("mgr1", detail["CreatedByName"]!.Value<string>(), "looked up again when read");
        Assert.AreEqual("mgr1", detail["ChangedByName"]!.Value<string>());

        // UserManager does not know the user any more: no name rather than the id
        env.Source.Users.RemoveAll(user => user.UserId == Env.Mgr1);
        detail = env.SendSingle(Env.View1, Env.Request(Requests.GET, record.Id.ToString()))["Workstation"]!;
        Assert.AreEqual(string.Empty, detail["CreatedByName"]!.Value<string>());
        Assert.AreEqual(Env.Mgr1.ToString(), detail["CreatedBy"]!.Value<string>(), "the id stays in its own field");

        // a renamed user shows the new name
        env.Source.Users.Add(new EmtUser(Env.Mgr1, "Max Mustermann"));
        detail = env.SendSingle(Env.View1, Env.Request(Requests.GET, record.Id.ToString()))["Workstation"]!;
        Assert.AreEqual("Max Mustermann", detail["CreatedByName"]!.Value<string>());
    }

    [TestMethod]
    public void UT_AUD_02_An_unknown_editor_is_stored_without_a_name_not_with_the_id()
    {
        var env = CreateEnv();
        env.Source.Users.RemoveAll(user => user.UserId == Env.Mgr2);

        var record = env.Create("WS-PICK-01", user: Env.Mgr2);

        Assert.AreEqual(string.Empty, env.Store.Records[record.Id].CreatedByName);
        Assert.AreEqual(string.Empty, env.Store.Records[record.Id].ChangedByName);
    }

    [TestMethod]
    public void UT_STORE_WS_03_A_record_written_before_the_new_fields_has_no_codes_and_no_user()
    {
        var record = new WorkstationRecord
        {
            Id = Guid.NewGuid(), Code = "WS-1", CodeKey = "WS-1", Description = "d", CreatedBy = Env.Mgr1, CreatedByName = "mgr1",
            ChangedBy = Env.Mgr1, ChangedByName = "mgr1", Version = 1, CreateRequestId = "c", LastRequestId = "c",
        };
        var state = WorkstationIlpMapper.ToIlpState(record);
        _ = state.Remove(new StringState("ErrorCodeIds"), out _);
        _ = state.Remove(new StringState("CurrentUserId"), out _);

        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
        Assert.AreEqual(0, parsed.ErrorCodeIds.Count);
        Assert.IsNull(parsed.CurrentUserId);
    }
}
