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

    // ---- BR-02: a user is the current user of one workstation at most (FEATURE-2026-003) ----

    private static WorkstationRecord CreateWith(Env env, string code, string name = "", Guid? currentUser = null, params Guid[] codes)
    {
        var result = env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(),
            new WorkstationInput { Code = code, Name = name, ErrorCodeIds = [.. codes], CurrentUserSent = currentUser is not null, CurrentUserId = currentUser });
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Workstation;
    }

    /// <summary>A workstation written before BR-02 existed, put on the store directly (the service rejects a second assignment); call Build() after.</summary>
    private static WorkstationRecord Seed(Env env, string code, Guid? currentUser, bool active = true)
    {
        var record = new WorkstationRecord
        {
            Id = Guid.NewGuid(), Code = code, CodeKey = CodeNormalizer.ToKey(code), Active = active, CurrentUserId = currentUser,
            CreatedBy = Env.Mgr1, CreatedByName = "mgr1", ChangedBy = Env.Mgr1, ChangedByName = "mgr1", Version = 1, CreateRequestId = Guid.NewGuid().ToString(),
        };
        env.Store.Records[record.Id] = record;
        return record;
    }

    private static void AssertUserAlreadyAssigned(JObject response, string code, string name)
    {
        AssertValidationKey(response, Fields.CURRENT_USER_ID, Keys.USER_ALREADY_ASSIGNED);
        Assert.AreEqual(1, ((JArray)response["ValidationErrors"]!).Count);
        Assert.AreEqual(code, response[Fields.ASSIGNED_WORKSTATION_CODE]!.Value<string>());
        Assert.AreEqual(name, response[Fields.ASSIGNED_WORKSTATION_NAME]!.Value<string>());
    }

    private static JObject SetUser(Env env, WorkstationRecord workstation, Guid? user) =>
        Update(env, Env.Mgr1, workstation, (Fields.CURRENT_USER_ID, user?.ToString()));

    [TestMethod]
    public void UT_WSA_07_Update_rejects_a_user_assigned_to_another_workstation_and_names_it()
    {
        var env = CreateEnv();
        var a = CreateWith(env, "WS-A", "Wareneingang 1", Env.View1, CodeA);
        var b = CreateWith(env, "WS-B", "Versand");
        var aBefore = env.Store.Records[a.Id].Clone();
        var bBefore = env.Store.Records[b.Id].Clone();
        var writes = env.Store.Writes;
        var changes = env.Changes.Count;

        var response = SetUser(env, b, Env.View1);

        AssertUserAlreadyAssigned(response, "WS-A", "Wareneingang 1");
        Assert.AreEqual(writes, env.Store.Writes, "nothing is written");
        Assert.AreEqual(changes, env.Changes.Count, "nothing is reported");
        foreach (var before in new[] { aBefore, bBefore })
        {
            var stored = env.Store.Records[before.Id];
            Assert.AreEqual(before.Version, stored.Version);
            Assert.AreEqual(before.History.Count, stored.History.Count);
            Assert.AreEqual(before.CurrentUserId, stored.CurrentUserId);
        }

        // the other workstation has no name: the name is '' (the frontend shows the code only)
        _ = CreateWith(env, "WS-C", currentUser: Env.Ed1);
        AssertUserAlreadyAssigned(SetUser(env, b, Env.Ed1), "WS-C", string.Empty);
    }

    [TestMethod]
    public void UT_WSA_08_Create_rejects_a_user_assigned_elsewhere_before_drawing_a_number_of_the_IdManager()
    {
        var env = new Env();
        var generator = new FakeCodeGenerator { Prefix = WorkstationConstants.CODE_PREFIX };
        env.CodeGenerator = generator;
        env.Build();
        var first = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.NAME, "Wareneingang 1"), (Fields.CURRENT_USER_ID, Env.View1.ToString())));
        Assert.IsTrue(first["Successful"]!.Value<bool>(), first.ToString());
        Assert.AreEqual(1, generator.Asked);

        var second = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c2", (Fields.NAME, "Versand"), (Fields.CURRENT_USER_ID, Env.View1.ToString())));

        AssertUserAlreadyAssigned(second, "WS10000001", "Wareneingang 1");
        Assert.AreEqual("c2", second[WorkstationConstants.Responses.CREATE]!.Value<string>());
        Assert.AreEqual(1, generator.Asked, "checked before the IdManager is asked");
        Assert.AreEqual(1, env.Index.Count);
        Assert.AreEqual(1, env.Store.Records.Count);
    }

    [TestMethod]
    public void UT_WSA_09_A_user_removed_from_one_workstation_can_be_assigned_to_another()
    {
        var env = CreateEnv();
        var a = CreateWith(env, "WS-A", currentUser: Env.View1);
        var b = CreateWith(env, "WS-B");

        var removed = SetUser(env, a, null);
        var assigned = SetUser(env, b, Env.View1);

        Assert.IsTrue(removed["Successful"]!.Value<bool>(), removed.ToString());
        Assert.IsTrue(assigned["Successful"]!.Value<bool>(), assigned.ToString());
        Assert.IsNull(env.Store.Records[a.Id].CurrentUserId);
        Assert.AreEqual(Env.View1, env.Store.Records[b.Id].CurrentUserId);
    }

    [TestMethod]
    public void UT_WSA_10_Old_data_with_a_user_on_two_workstations_can_still_be_saved_without_setting_the_user_again()
    {
        var env = CreateEnv();
        _ = Seed(env, "WS-A", Env.View1);
        var d = Seed(env, "WS-D", Env.View1);
        env.Build();

        var keep = Update(env, Env.Mgr1, d, ("Description", "new text"));
        Assert.IsTrue(keep["Successful"]!.Value<bool>(), keep.ToString());
        Assert.AreEqual(Env.View1, env.Store.Records[d.Id].CurrentUserId, "the user is kept");

        var same = SetUser(env, d, Env.View1);
        Assert.IsTrue(same["Successful"]!.Value<bool>(), "sending the unchanged user is no new assignment: " + same);

        var other = SetUser(env, d, Env.Ed1);
        Assert.IsTrue(other["Successful"]!.Value<bool>(), other.ToString());
        Assert.AreEqual(Env.Ed1, env.Store.Records[d.Id].CurrentUserId);

        AssertUserAlreadyAssigned(SetUser(env, d, Env.View1), "WS-A", string.Empty);
        Assert.AreEqual(Env.Ed1, env.Store.Records[d.Id].CurrentUserId);
    }

    [TestMethod]
    public void UT_WSA_11_An_inactive_workstation_counts_as_well()
    {
        var env = CreateEnv();
        var a = CreateWith(env, "WS-A", "Wareneingang 1", Env.View1);
        Assert.IsTrue(Update(env, Env.Mgr1, a, (Fields.ACTIVE, false))["Successful"]!.Value<bool>());
        var b = CreateWith(env, "WS-B");

        AssertUserAlreadyAssigned(SetUser(env, b, Env.View1), "WS-A", "Wareneingang 1");

        var created = env.Service.Create(Env.Mgr1, "c-inactive", new WorkstationInput { Code = "WS-C", CurrentUserSent = true, CurrentUserId = Env.View1 });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, created.Reason);
        Assert.AreEqual("WS-A", created.AssignedWorkstationCode);
    }

    [TestMethod]
    public async Task UT_WSA_12_Parallel_saves_assigning_the_same_user_let_exactly_one_through()
    {
        for (var round = 0; round < 10; round++)
        {
            var env = CreateEnv();
            var a = CreateWith(env, "WS-A");
            var b = CreateWith(env, "WS-B");
            using var barrier = new Barrier(2);

            WorkstationOperationResult<WorkstationRecord> Assign(WorkstationRecord workstation)
            {
                barrier.SignalAndWait();
                return env.Service.Update(Env.Mgr1, Guid.NewGuid().ToString(), workstation.Id, workstation.Version, new WorkstationInput { CurrentUserSent = true, CurrentUserId = Env.View1 });
            }

            var results = await Task.WhenAll(Task.Run(() => Assign(a)), Task.Run(() => Assign(b)));

            Assert.AreEqual(1, results.Count(result => result.Successful));
            Assert.AreEqual(Keys.USER_ALREADY_ASSIGNED, results.Single(result => !result.Successful).ValidationErrors.Single().MessageKey);
            Assert.AreEqual(1, env.Index.GetAll().Count(workstation => workstation.CurrentUserId == Env.View1));
        }

        // creates are checked under the lock as well
        var creates = CreateEnv();
        var created = Enumerable.Range(0, 8).AsParallel()
            .Select(i => creates.Service.Create(Env.Mgr1, $"p{i}", new WorkstationInput { Code = $"WS-P{i}", CurrentUserSent = true, CurrentUserId = Env.Ed1 }))
            .ToList();
        Assert.AreEqual(1, created.Count(result => result.Successful));
        Assert.IsTrue(created.Where(result => !result.Successful).All(result => result.ValidationErrors.Single().MessageKey == Keys.USER_ALREADY_ASSIGNED));
        Assert.AreEqual(1, creates.Index.Count);
    }

    [TestMethod]
    public void UT_WSA_13_Removing_or_keeping_a_user_is_never_checked_and_an_unknown_user_can_be_replaced()
    {
        var env = CreateEnv();
        var a = CreateWith(env, "WS-A", currentUser: Env.View1);
        Assert.IsTrue(SetUser(env, a, null)["Successful"]!.Value<bool>());
        Assert.IsTrue(SetUser(env, a, Env.View1)["Successful"]!.Value<bool>());
        Assert.IsTrue(Update(env, Env.Mgr1, a, (Fields.CURRENT_USER_ID, ""))["Successful"]!.Value<bool>());
        Assert.IsNull(env.Store.Records[a.Id].CurrentUserId);

        // a user UserManager does not know any more (EX-10)
        var gone = Guid.NewGuid();
        var x = Seed(env, "WS-X", gone);
        var y = Seed(env, "WS-Y", gone);
        // old data: the same user on two workstations
        _ = Seed(env, "WS-D1", Env.Op1);
        var d2 = Seed(env, "WS-D2", Env.Op1);
        env.Build();

        Assert.IsTrue(SetUser(env, x, null)["Successful"]!.Value<bool>(), "the unknown user can be removed");
        Assert.IsTrue(SetUser(env, y, Env.Ed1)["Successful"]!.Value<bool>(), "and replaced by a user at no other workstation");
        Assert.AreEqual(Env.Ed1, env.Store.Records[y.Id].CurrentUserId);

        var saved = Update(env, Env.Mgr1, d2, (Fields.CURRENT_USER_ID, Env.Op1.ToString()), ("Description", "x"));
        Assert.IsTrue(saved["Successful"]!.Value<bool>(), "the unchanged user is not checked: " + saved);
    }

    [TestMethod]
    public void UT_WSA_14_Without_Edit_the_assignment_is_forbidden_before_BR_02_is_looked_at()
    {
        var env = CreateEnv();
        _ = CreateWith(env, "WS-A", currentUser: Env.Ed1);
        var b = CreateWith(env, "WS-B", string.Empty, null, CodeA);
        var before = env.Store.Records[b.Id].Clone();

        foreach (var user in new[] { Env.View1, Env.Op1 })
        {
            var response = Update(env, user, b, (Fields.CURRENT_USER_ID, Env.Ed1.ToString()), (Fields.ERROR_CODE_IDS, Ids(CodeB)));

            Assert.AreEqual(Reasons.FORBIDDEN, response["Reason"]!.Value<string>(), response.ToString());
            Assert.IsNull(response["ValidationErrors"]);
            Assert.IsNull(response[Fields.ASSIGNED_WORKSTATION_CODE], "nothing about the other workstation");
            Assert.IsNull(response[Fields.ASSIGNED_WORKSTATION_NAME]);
        }

        var stored = env.Store.Records[b.Id];
        Assert.AreEqual(before.Version, stored.Version);
        Assert.IsNull(stored.CurrentUserId);
        CollectionAssert.AreEqual(new[] { CodeA }, stored.ErrorCodeIds);
    }

    [TestMethod]
    public void UT_WSA_15_Create_permission_saves_user_and_codes_and_a_code_may_be_on_several_workstations()
    {
        var env = CreateEnv();
        var a = CreateWith(env, "WS-A", string.Empty, Env.View1, CodeA);

        var response = env.SendSingle(Env.Cr1, Env.Request(Requests.CREATE, "c-cr1",
            (Fields.CODE, "WS-B"), (Fields.CURRENT_USER_ID, Env.Op1.ToString()), (Fields.ERROR_CODE_IDS, Ids(CodeA, CodeB))));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        var created = env.Index.GetAll().Single(workstation => workstation.Code == "WS-B");
        Assert.AreEqual(Env.Op1, created.CurrentUserId);
        CollectionAssert.AreEqual(new[] { CodeA, CodeB }, created.ErrorCodeIds);
        CollectionAssert.AreEqual(new[] { CodeA }, env.Store.Records[a.Id].ErrorCodeIds, "the other workstation keeps the shared code (BR-03)");
    }

    // ---- at most 8 error codes per workstation (FEATURE-2026-006) ----

    /// <summary>Puts this many more active codes into the catalog and loads it.</summary>
    private static Guid[] AddCodes(Env env, int count)
    {
        var ids = Enumerable.Range(1, count).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < count; i++)
        {
            env.CatalogStorage.Codes[ids[i]] = new ErrorCode { Id = ids[i], Code = $"E-2{i:00}", Title = $"Code {i}", Active = true };
        }

        env.Build();
        return ids;
    }

    [TestMethod]
    public void UT_WSA_16_Create_and_update_accept_8_error_codes_and_reject_9()
    {
        var env = CreateEnv();
        var codes = AddCodes(env, 9);

        var rejected = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c9", (Fields.CODE, "WS-A"), (Fields.ERROR_CODE_IDS, Ids(codes))));
        AssertValidationKey(rejected, Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_TOO_MANY);
        Assert.AreEqual(0, env.Store.Records.Count, "nothing is created");

        var created = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c8", (Fields.CODE, "WS-A"), (Fields.ERROR_CODE_IDS, Ids([.. codes[..8], codes[0]]))));
        Assert.IsTrue(created["Successful"]!.Value<bool>(), "a duplicate does not count: " + created);
        var workstation = env.Index.GetAll().Single();

        AssertValidationKey(Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(codes))), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_TOO_MANY);
        CollectionAssert.AreEqual(codes[..8], env.Store.Records[workstation.Id].ErrorCodeIds);

        var swapped = Update(env, Env.Mgr1, workstation, (Fields.ERROR_CODE_IDS, Ids(codes[1..])));
        Assert.IsTrue(swapped["Successful"]!.Value<bool>(), swapped.ToString());
        CollectionAssert.AreEqual(codes[1..], env.Store.Records[workstation.Id].ErrorCodeIds);
    }

    [TestMethod]
    public void UT_WSA_17_Old_data_with_more_than_8_error_codes_can_be_kept_or_reduced_but_gets_no_new_code()
    {
        var env = CreateEnv();
        var codes = AddCodes(env, 11);
        var old = Seed(env, "WS-OLD", null);
        old.ErrorCodeIds = [.. codes[..10]];
        env.Build();

        var kept = Update(env, Env.Mgr1, old, ("Description", "new text"), (Fields.ERROR_CODE_IDS, Ids(codes[..10])));
        Assert.IsTrue(kept["Successful"]!.Value<bool>(), kept.ToString());

        AssertValidationKey(Update(env, Env.Mgr1, old, (Fields.ERROR_CODE_IDS, Ids(codes[1..]))), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_TOO_MANY);

        var reduced = Update(env, Env.Mgr1, old, (Fields.ERROR_CODE_IDS, Ids(codes[..9])));
        Assert.IsTrue(reduced["Successful"]!.Value<bool>(), reduced.ToString());
        CollectionAssert.AreEqual(codes[..9], env.Store.Records[old.Id].ErrorCodeIds);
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
