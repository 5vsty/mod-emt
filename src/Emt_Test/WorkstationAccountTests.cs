using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Security;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// FEATURE-2026-006: the window no longer picks a user; it creates the account of a new workstation in UserManager and then sends its id.
/// The backend lists the logins that are taken (for the people who may create such an account) and keeps the user of a workstation when
/// an update does not send one.
/// </summary>
[TestClass]
public class WorkstationAccountTests
{
    private static Env CreateEnv()
    {
        var env = new Env();
        env.Source.Logins.AddRange(["mgr1", "WS-0001", "scanner01", "ws-0001"]);
        env.Build();
        return env;
    }

    private static List<string> LoginsOf(JObject response) => ((JArray)response["Logins"]!).Select(login => login.Value<string>()!).ToList();

    [TestMethod]
    public void UT_ACC_01_The_options_list_the_taken_logins_to_whoever_may_create_or_edit_a_workstation()
    {
        var env = CreateEnv();

        foreach (var user in new[] { Env.Mgr1, Env.Cr1, Env.Ed1 })
        {
            var response = env.SendSingle(user, Env.Request(Requests.GET_OPTIONS, "o1"));
            Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
            CollectionAssert.AreEqual(new[] { "mgr1", "scanner01", "WS-0001" }, LoginsOf(response), $"{user}: once per login regardless of the case, sorted");
        }
    }

    [TestMethod]
    public void UT_ACC_02_A_reader_gets_no_logins()
    {
        var env = CreateEnv();

        var response = env.SendSingle(Env.View1, Env.Request(Requests.GET_OPTIONS, "o1"));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual(0, LoginsOf(response).Count);
    }

    [TestMethod]
    public void UT_ACC_03_UserManager_not_available_gives_no_logins()
    {
        var env = CreateEnv();
        var permissions = new EmtPermissionService(new NoLoginsSource());

        Assert.AreEqual(0, permissions.GetAllLogins().Count);

        env.Source.Available = false;
        Assert.AreEqual(0, env.Permissions.GetAllLogins().Count, "users.json not readable");
    }

    [TestMethod]
    public void UT_ACC_04_A_new_workstation_takes_the_id_of_its_new_account()
    {
        var env = CreateEnv();
        var account = Guid.NewGuid();
        env.Source.Users.Add(new EmtUser(account, "WS-0002"));

        var response = env.SendSingle(Env.Cr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-0100"), (Fields.NAME, "Packing"), (Fields.CURRENT_USER_ID, account.ToString())));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual(account.ToString(), response["Workstation"]![Fields.CURRENT_USER_ID]!.Value<string>());
    }

    [TestMethod]
    public void UT_ACC_05_An_update_without_CurrentUserId_keeps_the_account_of_the_workstation()
    {
        var env = CreateEnv();
        var account = Guid.NewGuid();
        env.Source.Users.Add(new EmtUser(account, "WS-0003"));
        var created = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-0101"), (Fields.NAME, "Packing"), (Fields.CURRENT_USER_ID, account.ToString())));
        Assert.IsTrue(created["Successful"]!.Value<bool>(), created.ToString());
        var workstation = (JObject)created["Workstation"]!;

        var response = env.SendSingle(Env.Ed1, Env.Request(Requests.UPDATE, "u1",
            ("WorkstationId", workstation["Id"]!.Value<string>()), ("ExpectedVersion", workstation["Version"]!.Value<long>()), (Fields.NAME, "Packing 2")));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual("Packing 2", response["Workstation"]![Fields.NAME]!.Value<string>());
        Assert.AreEqual(account.ToString(), response["Workstation"]![Fields.CURRENT_USER_ID]!.Value<string>());
    }

    [TestMethod]
    public void UT_ACC_06_The_logins_of_both_schemas_are_read_from_users_json()
    {
        var withCredentials = Guid.NewGuid();
        var legacy = Guid.NewGuid();

        var credentials = new ListState<IBaseState>($"{IlpPermissionSource.USERS_PATH}/{withCredentials}/Credentials");
        foreach (var alias in new[] { "ws-0004", "", "ws-0004-backup" })
        {
            var credential = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
            credential[new StringState("Alias")] = new StringState(alias);
            credentials.Add(credential);
        }

        var first = new DictionaryState<StringState, IBaseState>($"{IlpPermissionSource.USERS_PATH}/{withCredentials}");
        first[new StringState("Credentials")] = credentials;
        var second = new DictionaryState<StringState, IBaseState>($"{IlpPermissionSource.USERS_PATH}/{legacy}");
        second[new StringState("Alias")] = new StringState("ben");

        var users = new DictionaryState<StringState, IBaseState>(IlpPermissionSource.USERS_PATH);
        users[new StringState(withCredentials.ToString())] = first;
        users[new StringState(legacy.ToString())] = second;
        users[new StringState("not-a-user")] = new StringState("x");

        var ilp = new FakeIlp();
        ilp.Put(first);
        ilp.Put(second);
        ilp.Put(users);

        var source = new IlpPermissionSource(ilp);
        Assert.IsTrue(source.TryGetLogins(out var logins));
        CollectionAssert.AreEquivalent(new[] { "ws-0004", "ws-0004-backup", "ben" }, logins.ToArray());

        Assert.IsFalse(new IlpPermissionSource(new FakeIlp()).TryGetLogins(out var none), "no users.json");
        Assert.AreEqual(0, none.Count);
    }

    // ---- funcAssignWorkstationAccount: workstation first, then its account (login = code) ----

    private static JObject Assign(Env env, Guid caller, string token, Guid workstationId, Guid account) =>
        env.SendSingle(caller, Env.Request(Requests.ASSIGN_ACCOUNT, token, ("WorkstationId", workstationId.ToString()), (Fields.CURRENT_USER_ID, account.ToString())));

    private static Guid NewAccount(Env env, string login)
    {
        var account = Guid.NewGuid();
        env.Source.Users.Add(new EmtUser(account, login));
        return account;
    }

    [TestMethod]
    public void UT_ACC_07_Whoever_may_create_a_workstation_gives_it_its_account()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-0200");
        var account = NewAccount(env, "WS-0200");

        var response = Assign(env, Env.Cr1, "a1", workstation.Id, account);

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual("a1", response[WorkstationConstants.Responses.ASSIGN_ACCOUNT]!.Value<string>());
        Assert.AreEqual(account.ToString(), response["Workstation"]![Fields.CURRENT_USER_ID]!.Value<string>());
        var stored = env.Service.Get(Env.Mgr1, workstation.Id).Value!;
        Assert.AreEqual(account, stored.CurrentUserId);
        Assert.AreEqual(workstation.Version + 1, stored.Version);
        Assert.AreEqual(workstation.Name, stored.Name, "nothing else changes");
        Assert.IsTrue(stored.History.Count > workstation.History.Count, "the change of the user is in the history");

        Assert.IsTrue(Assign(env, Env.Ed1, "a2", workstation.Id, account)["Successful"]!.Value<bool>(), "the same account again (Edit only) is fine");
        Assert.AreEqual(stored.Version, env.Service.Get(Env.Mgr1, workstation.Id).Value!.Version, "and writes nothing");
    }

    [TestMethod]
    public void UT_ACC_08_An_account_that_is_set_is_never_replaced()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-0201");
        var first = NewAccount(env, "WS-0201");
        var other = NewAccount(env, "someone");
        Assert.IsTrue(Assign(env, Env.Mgr1, "a1", workstation.Id, first)["Successful"]!.Value<bool>());

        var response = Assign(env, Env.Mgr1, "a2", workstation.Id, other);

        Assert.AreEqual(WorkstationConstants.Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>());
        Assert.AreEqual(WorkstationConstants.MessageKeys.ACCOUNT_ALREADY_SET, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
        Assert.AreEqual(first, env.Service.Get(Env.Mgr1, workstation.Id).Value!.CurrentUserId);
    }

    [TestMethod]
    public void UT_ACC_09_Assigning_needs_Read_and_Create_or_Edit()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-0202");
        var account = NewAccount(env, "WS-0202");

        foreach (var caller in new[] { Env.View1, Env.Op1, Env.De1, Env.Ne1 })
        {
            Assert.AreEqual(WorkstationConstants.Reasons.FORBIDDEN, Assign(env, caller, "a-" + caller, workstation.Id, account)["Reason"]!.Value<string>(), caller.ToString());
        }

        Assert.IsNull(env.Service.Get(Env.Mgr1, workstation.Id).Value!.CurrentUserId);
    }

    [TestMethod]
    public void UT_ACC_10_The_account_has_to_be_known_and_free()
    {
        var env = CreateEnv();
        var workstation = env.Create("WS-0203");
        var other = env.Create("WS-0204");
        var account = NewAccount(env, "WS-0204");
        Assert.IsTrue(Assign(env, Env.Mgr1, "a1", other.Id, account)["Successful"]!.Value<bool>());

        var unknown = Assign(env, Env.Mgr1, "a2", workstation.Id, Guid.NewGuid());
        Assert.AreEqual(WorkstationConstants.MessageKeys.USER_UNKNOWN, unknown["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());

        var taken = Assign(env, Env.Mgr1, "a3", workstation.Id, account);
        Assert.AreEqual(WorkstationConstants.MessageKeys.USER_ALREADY_ASSIGNED, taken["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
        Assert.AreEqual("WS-0204", taken[Fields.ASSIGNED_WORKSTATION_CODE]!.Value<string>());

        var missing = Assign(env, Env.Mgr1, "a4", Guid.NewGuid(), NewAccount(env, "x"));
        Assert.AreEqual(WorkstationConstants.Reasons.NOT_FOUND, missing["Reason"]!.Value<string>());
    }

    /// <summary>UT-TYP-06 (FEATURE-2026-007, 05 ADR-05): only a workstation of type EMT gets an account.</summary>
    [TestMethod]
    public void UT_TYP_06_A_workstation_of_another_type_gets_no_account()
    {
        var env = CreateEnv();
        var created = env.Service.Create(Env.Mgr1, "c1", new WorkstationInput { Code = "WS-0300", TypeSent = true, Type = WorkstationConstants.Types.INSTRUCTIONS });
        Assert.IsTrue(created.Successful, created.Reason);
        var workstation = created.Value!.Workstation;
        var account = NewAccount(env, "WS-0300");

        var response = Assign(env, Env.Mgr1, "a1", workstation.Id, account);

        Assert.AreEqual(WorkstationConstants.Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>(), response.ToString());
        Assert.AreEqual(Fields.CURRENT_USER_ID, response["ValidationErrors"]![0]!["Field"]!.Value<string>());
        Assert.AreEqual(WorkstationConstants.MessageKeys.ACCOUNT_NOT_ALLOWED, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
        var stored = env.Service.Get(Env.Mgr1, workstation.Id).Value!;
        Assert.IsNull(stored.CurrentUserId);
        Assert.AreEqual(workstation.Version, stored.Version, "nothing written");

        // an EMT workstation still gets its account as before
        var emt = env.Create("WS-0301");
        Assert.IsTrue(Assign(env, Env.Mgr1, "a2", emt.Id, NewAccount(env, "WS-0301"))["Successful"]!.Value<bool>());
    }

    /// <summary>A source that does not implement the logins: the default of the interface.</summary>
    private sealed class NoLoginsSource : IPermissionSource
    {
        public bool TryGetGrantedIds(string permission, out IReadOnlyCollection<Guid> ids)
        {
            ids = [];
            return true;
        }

        public IReadOnlyCollection<Guid> GetGroupIdsOfUser(Guid userId) => [];

        public bool TryGetGroupMembers(Guid groupId, out IReadOnlyCollection<Guid> members)
        {
            members = [];
            return false;
        }

        public bool TryGetUsers(out IReadOnlyList<EmtUser> users)
        {
            users = [];
            return true;
        }
    }
}
