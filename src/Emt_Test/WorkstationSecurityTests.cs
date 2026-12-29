using FSDEV.FES.Server.Client;
using FSDEV.FES.Server.Client.Sessions;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Security;
using Newtonsoft.Json.Linq;
using System.Reflection;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using P = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationSecurityTests
{
    private const string TABLE_ID = "6e66699f-b266-4989-bbdc-4a4fc40a05df";

    /// <summary>A valid request for each of the five functions, so a refusal can only come from the permission check.</summary>
    private static Dictionary<string, JObject> ValidRequests(Guid workstationId, long version) => new()
    {
        [Requests.GET_SNAPSHOT] = Env.Request(Requests.GET_SNAPSHOT, "s1"),
        [Requests.GET] = Env.Request(Requests.GET, workstationId.ToString()),
        [Requests.CREATE] = Env.Request(Requests.CREATE, Guid.NewGuid().ToString(), ("Code", $"WS-{Guid.NewGuid():N}"[..20]), ("Description", "New")),
        [Requests.UPDATE] = Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(), ("WorkstationId", workstationId.ToString()), ("ExpectedVersion", version), ("Description", "Changed")),
        [Requests.DELETE] = Env.Request(Requests.DELETE, "d1", ("WorkstationId", workstationId.ToString())),
    };

    private static Dictionary<string, JObject> SendAll(Env env, Guid userId, Guid workstationId)
    {
        var version = env.Index.TryGet(workstationId, out var current) ? current.Version : 1;
        return ValidRequests(workstationId, version).ToDictionary(entry => entry.Key, entry => env.SendSingle(userId, entry.Value));
    }

    private static void AssertForbiddenWithoutData(JObject response, string function)
    {
        Assert.IsFalse(response["Successful"]!.Value<bool>(), function);
        Assert.AreEqual(Reasons.FORBIDDEN, response["Reason"]!.Value<string>(), function);
        foreach (var key in new[] { "Workstations", "Workstation", "WorkstationId" })
        {
            Assert.IsNull(response[key], $"{function} must not contain {key}");
        }
    }

    private static void AssertAllowed(Dictionary<string, JObject> responses, string[] allowed)
    {
        foreach (var (function, response) in responses)
        {
            if (allowed.Contains(function))
            {
                Assert.IsTrue(response["Successful"]!.Value<bool>(), $"{function}: {response}");
            }
            else
            {
                AssertForbiddenWithoutData(response, function);
            }
        }
    }

    [TestMethod]
    public void UT_SEC_01_A_user_without_workstation_permission_gets_forbidden_for_everything_and_nothing_changes()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        foreach (var (function, response) in SendAll(env, Env.Op1, workstation.Id))
        {
            AssertForbiddenWithoutData(response, function);
        }

        Assert.AreEqual(1, env.Index.Count);
        Assert.AreEqual(1L, env.Index.GetAll().Single().Version);
        Assert.AreEqual(0, env.Subscribers.Count, "op1 is not subscribed");
    }

    [TestMethod]
    public void UT_SEC_01_The_emt_permissions_do_not_grant_workstation_permissions_and_vice_versa()
    {
        var env = new Env();

        Assert.IsTrue(env.Permissions.HasPermission(Env.Op1, Constants.Permissions.REPORT_ERRORS));
        Assert.IsFalse(env.Service.CanRead(Env.Op1));
        Assert.IsTrue(env.Service.CanRead(Env.View1));
        Assert.IsFalse(env.Permissions.HasPermission(Env.Mgr1, Constants.Permissions.MANAGE_ERRORS));
    }

    private static (WsMessageContext<Session, Websocket> Context, Guid WebsocketId) CreateTableContext(Guid userId, string modelId)
    {
        var session = new Session(Guid.NewGuid(), userId, "test");
        var websocket = new Websocket();
        websocket.InitializeWebsocket(session.SessionId, Guid.NewGuid());
        var message = new JObject { ["ID"] = TABLE_ID, ["funcRequestEntries"] = modelId };
        return (new WsMessageContext<Session, Websocket>(session, websocket, new JArray(message)), websocket.WebsocketId);
    }

    [TestMethod]
    public void UT_SEC_02_The_table_is_only_served_to_users_with_Read_Workstations()
    {
        var env = new Env();
        var fes = new FakeFesClient();
        var client = new AuthorizingFesClient(fes, Guid.Parse(WorkstationConstants.Tables.WORKSTATION_LIST), userId => env.Permissions.HasPermission(userId, P.READ));
        var received = new List<Guid>();
        _ = client.TryAddMessageHandler("table", (in WsMessageContext<Session, Websocket> context) => received.Add(context.session.UserGuid));

        foreach (var user in new[] { Env.Op1, Env.View1, Env.Ne1, Env.UserA, Env.UserB })
        {
            fes.MessageHandlers["table"](CreateTableContext(user, WorkstationConstants.Tables.WORKSTATION_LIST).Context);
        }

        CollectionAssert.AreEqual(new[] { Env.View1, Env.UserB }, received);
    }

    [TestMethod]
    public void UT_SEC_03_Read_only_allows_snapshot_and_detail_but_no_change()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        AssertAllowed(SendAll(env, Env.View1, workstation.Id), [Requests.GET_SNAPSHOT, Requests.GET]);
        Assert.AreEqual("Picking", env.Index.GetAll().Single().Description);
    }

    [TestMethod]
    public void UT_SEC_04_Create_permission_only_creates()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        AssertAllowed(SendAll(env, Env.Cr1, workstation.Id), [Requests.GET_SNAPSHOT, Requests.GET, Requests.CREATE]);
        Assert.AreEqual(2, env.Index.Count);
    }

    [TestMethod]
    public void UT_SEC_05_Edit_permission_only_edits()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        AssertAllowed(SendAll(env, Env.Ed1, workstation.Id), [Requests.GET_SNAPSHOT, Requests.GET, Requests.UPDATE]);
        Assert.AreEqual("Changed", env.Index.GetAll().Single().Description);
    }

    [TestMethod]
    public void UT_SEC_06_Delete_permission_only_deletes()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        AssertAllowed(SendAll(env, Env.De1, workstation.Id), [Requests.GET_SNAPSHOT, Requests.GET, Requests.DELETE]);
        Assert.AreEqual(0, env.Index.Count);
    }

    [TestMethod]
    public void UT_SEC_07_Edit_without_Read_is_forbidden()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        foreach (var (function, response) in SendAll(env, Env.Ne1, workstation.Id))
        {
            AssertForbiddenWithoutData(response, function);
        }

        Assert.AreEqual(Reasons.FORBIDDEN, env.Service.Update(Env.Ne1, "u", workstation.Id, 1, new WorkstationInput { Description = "x" }).Reason, "the service checks too");
        Assert.AreEqual("Picking", env.Index.GetAll().Single().Description);
    }

    [TestMethod]
    public void UT_SEC_08_Permissions_come_from_group_ids_not_from_group_names()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        foreach (var (function, response) in SendAll(env, Env.UserA, workstation.Id))
        {
            AssertForbiddenWithoutData(response, function);
        }

        AssertAllowed(SendAll(env, Env.UserB, workstation.Id), [.. WorkstationConstants.Requests.ALL]);
    }

    [TestMethod]
    public void UT_SEC_09_The_permission_is_evaluated_again_for_every_request_and_every_push()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        var websocket = Guid.NewGuid();
        Assert.IsTrue(env.SendSingle(Env.Mgr2, Env.Request(Requests.GET_SNAPSHOT, "s1"), websocket)["Successful"]!.Value<bool>());

        env.Source.Revoke(P.READ, Env.Mgr2);

        var update = env.SendSingle(Env.Mgr2, Env.Request(Requests.UPDATE, "u1", ("WorkstationId", workstation.Id.ToString()), ("ExpectedVersion", 1), ("Description", "B")), websocket);
        AssertForbiddenWithoutData(update, Requests.UPDATE);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u2", workstation.Id, 1, new WorkstationInput { Description = "A" }).Successful);
        Assert.IsFalse(env.Sender.Sent.Any(sent => sent.WebsocketId == websocket), "no push after the permission was revoked");
        Assert.IsFalse(env.Subscribers.Contains(websocket), "unsubscribed");

        env.Source.Grant(P.READ, Env.Mgr2);
        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u3", workstation.Id, 2, new WorkstationInput { Description = "C" }).Successful);
        Assert.IsFalse(env.Sender.Sent.Any(sent => sent.WebsocketId == websocket), "after a loss the websocket has to ask for the snapshot again");
    }

    [TestMethod]
    public void UT_SEC_10_Nobody_has_access_while_no_group_is_granted_the_permissions()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        env.Source.Granted.Clear();

        foreach (var user in new[] { Env.Mgr1, Env.View1, Env.UserB })
        {
            foreach (var (function, response) in SendAll(env, user, workstation.Id))
            {
                AssertForbiddenWithoutData(response, function);
            }
        }

        Assert.AreEqual(1, env.Index.Count);
    }

    [TestMethod]
    public void UT_SEC_11_Without_permission_data_everything_is_denied()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        env.Source.Available = false;

        foreach (var (function, response) in SendAll(env, Env.Mgr1, workstation.Id))
        {
            AssertForbiddenWithoutData(response, function);
        }
    }

    // ---- requests of the Workstation view mode sent directly, past the buttons (UT-SEC-12, AC-89) ----

    private static readonly (string Name, Guid Id)[] MatrixUsers =
        [("view1", Env.View1), ("cr1", Env.Cr1), ("ed1", Env.Ed1), ("de1", Env.De1), ("ne1", Env.Ne1), ("mgr1", Env.Mgr1)];

    /// <summary>
    /// Sends the request as each user of AC-89 straight to the handler, every time on a fresh site with one placed workstation (Hall1Eg,
    /// version 1) and a websocket of mgr2 subscribed. An allowed user writes once and the change is pushed; a refused user gets Forbidden
    /// without data, is not subscribed, nothing is written, nothing changes and nothing is pushed.
    /// </summary>
    private static void AssertMatrix(string function, Func<WorkstationRecord, JObject> request, Guid[] allowed, Action<Env, WorkstationRecord, JObject> assertAllowed)
    {
        foreach (var (name, user) in MatrixUsers)
        {
            var env = new Env();
            var workstation = env.Create("WS-PICK-01", position: Env.Hall1Eg);
            var observer = Guid.NewGuid();
            Assert.IsTrue(env.SendSingle(Env.Mgr2, Env.Request(Requests.GET_SNAPSHOT, "s0"), observer)["Successful"]!.Value<bool>());
            var writes = env.Store.Writes;
            var changes = env.Changes.Count;
            var websocket = Guid.NewGuid();
            var label = $"{function} of {name}";

            var response = env.SendSingle(user, request(workstation), websocket);

            Assert.IsFalse(env.Subscribers.Contains(websocket), $"{label}: only the snapshot subscribes");
            if (allowed.Contains(user))
            {
                Assert.IsTrue(response["Successful"]!.Value<bool>(), $"{label}: {response}");
                Assert.AreEqual(writes + 1, env.Store.Writes, $"{label} writes once");
                Assert.AreEqual(1, env.Sender.Sent.Count(sent => sent.WebsocketId == observer), $"{label} is pushed");
                assertAllowed(env, workstation, response);
                continue;
            }

            AssertForbiddenWithoutData(response, label);
            Assert.AreEqual(writes, env.Store.Writes, $"{label} writes nothing");
            Assert.AreEqual(changes, env.Changes.Count, $"{label} changes nothing");
            Assert.IsFalse(env.Sender.Sent.Any(sent => sent.WebsocketId == observer), $"{label} pushes nothing");
            Assert.AreEqual(1, env.Index.Count, label);
            Assert.IsTrue(env.Index.TryGet(workstation.Id, out var current), label);
            Assert.AreEqual(Env.Hall1Eg, current.Position, label);
            Assert.AreEqual(1L, current.Version, label);
        }
    }

    [TestMethod]
    public void UT_SEC_12_Creating_a_workstation_with_a_position_needs_Read_and_Create()
    {
        AssertMatrix(
            $"{Requests.CREATE} with Position",
            _ => Env.Request(Requests.CREATE, Guid.NewGuid().ToString(), ("Code", "WS-PICK-14"), ("Description", "Picking 14"), ("Position", Env.Hall2Og.ToJson())),
            [Env.Cr1, Env.Mgr1],
            (env, _, response) =>
            {
                Assert.AreEqual(2, env.Index.Count);
                Assert.IsTrue(env.Index.TryGetByCodeKey("WS-PICK-14", out var created));
                Assert.AreEqual(Env.Hall2Og, created.Position);
                Assert.AreEqual("Halle102", response["Workstation"]!["Position"]!["Hall"]!.Value<string>());
            });
    }

    [TestMethod]
    public void UT_SEC_12_Changing_only_the_position_needs_Read_and_Edit()
    {
        AssertMatrix(
            $"{Requests.UPDATE} of Position",
            workstation => Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(), ("WorkstationId", workstation.Id.ToString()), ("ExpectedVersion", workstation.Version), ("Position", Env.Hall2Og.ToJson())),
            [Env.Ed1, Env.Mgr1],
            (env, workstation, _) =>
            {
                Assert.IsTrue(env.Index.TryGet(workstation.Id, out var updated));
                Assert.AreEqual(Env.Hall2Og, updated.Position);
                Assert.AreEqual(workstation.Description, updated.Description, "the fields that were not sent keep their value");
                Assert.AreEqual(2L, updated.Version);
            });
    }

    [TestMethod]
    public void UT_SEC_12_Removing_the_position_needs_Read_and_Edit()
    {
        AssertMatrix(
            $"{Requests.UPDATE} with Position null",
            workstation => Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(), ("WorkstationId", workstation.Id.ToString()), ("ExpectedVersion", workstation.Version), ("Position", null)),
            [Env.Ed1, Env.Mgr1],
            (env, workstation, _) =>
            {
                Assert.IsTrue(env.Index.TryGet(workstation.Id, out var updated));
                Assert.IsNull(updated.Position);
                Assert.AreEqual(2L, updated.Version);
            });
    }

    [TestMethod]
    public void UT_SEC_12_Deleting_a_workstation_needs_Read_and_Delete()
    {
        AssertMatrix(
            Requests.DELETE,
            workstation => Env.Request(Requests.DELETE, "d1", ("WorkstationId", workstation.Id.ToString())),
            [Env.De1, Env.Mgr1],
            (env, workstation, _) => Assert.IsFalse(env.Index.TryGet(workstation.Id, out var _)));
    }

    // ---- start failed: a change is still checked for its permission first (moved from UT-POS-07 to funcUpdateWorkstation, 05 ADR-017) ----

    [TestMethod]
    public void UT_ISO_01_An_unavailable_start_answers_an_update_with_unavailable_and_still_checks_Edit_first()
    {
        var permissions = new Env().Permissions;
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.ROOT));
        ilp.Put(new StringState(WorkstationConstants.Paths.WORKSTATIONS, "wrong type"));
        var unavailable = Emt_Server.Workstations.WorkstationModule.Build(ilp, new FakeFesClient(), permissions, Env.ConfigJson(), 1000, new FSDEV.Common.Translations.Translations("none"), new FakeClock())!;
        Assert.IsFalse(unavailable.Handler!.IsAvailable);

        static JObject Update() => Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(), ("WorkstationId", Guid.NewGuid().ToString()), ("ExpectedVersion", 1), ("Position", Env.Hall2Og.ToJson()));

        var context = Env.CreateContext(Env.Ed1, Guid.NewGuid(), Update());
        unavailable.Handler.HandleMessage(context);
        Assert.AreEqual(Reasons.UNAVAILABLE, ((JObject)context.ResponseQueue.Single()[0])["Reason"]!.Value<string>());

        context = Env.CreateContext(Env.View1, Guid.NewGuid(), Update());
        unavailable.Handler.HandleMessage(context);
        Assert.AreEqual(Reasons.FORBIDDEN, ((JObject)context.ResponseQueue.Single()[0])["Reason"]!.Value<string>(), "without Edit still Forbidden");
    }

    // ---- dispatch next to the EMT handler (UT-DISP-01) ----

    [TestMethod]
    public void UT_DISP_01_Workstation_messages_are_ignored_by_the_emt_handler_and_emt_messages_by_the_workstation_handler()
    {
        var emt = new TestEnvironment();
        var emtHandler = new Emt_Server.MessageHandler.MessageHandler(emt.Errors, emt.Admin, emt.MyErrors);
        emtHandler.RegisterHandlers();
        var env = new Env();

        foreach (var request in ValidRequests(Guid.NewGuid(), 1).Values)
        {
            var context = TestEnvironment.CreateContext(TestEnvironment.Hana, request);
            emtHandler.HandleMessage(context);
            Assert.AreEqual(0, context.ResponseQueue.Count(), $"the EMT handler answered {request}");
        }

        var submit = new JObject
        {
            ["ID"] = Constants.Frontend.EMT_GUID,
            [Constants.Frontend.Requests.SUBMIT_ERROR] = "t",
            ["ClientRequestId"] = Guid.NewGuid().ToString(),
            ["ErrorCodeId"] = emt.ScanCode.ToString(),
        };
        Assert.AreEqual(0, env.Send(Env.Mgr1, submit).Count, "the workstation handler answered funcSubmitError");

        var otherModule = Env.Request(Requests.GET_SNAPSHOT, "s1");
        otherModule["ID"] = Guid.NewGuid().ToString();
        Assert.AreEqual(0, env.Send(Env.Mgr1, otherModule).Count, "a message of another module is ignored");
    }

    // ---- IlpPermissionSource per scope (UT-PERM-REG-01) ----

    private static readonly Guid EmtUser = Guid.Parse("d0000000-0000-0000-0000-000000000001");
    private static readonly Guid WorkstationUser = Guid.Parse("d0000000-0000-0000-0000-000000000002");
    private static readonly Guid BothScopesUser = Guid.Parse("d0000000-0000-0000-0000-000000000003");

    private static ListState<IBaseState> Members(params Guid[] ids)
    {
        var members = new ListState<IBaseState>(Guid.NewGuid().ToString());
        foreach (var id in ids)
        {
            members.Add(new StringState(id.ToString()));
        }

        return members;
    }

    /// <summary>
    /// The EMT permissions list EmtUser in the EMT scope and WorkstationUser in the workstation scope; the workstation permissions the other
    /// way round. BothScopesUser is in the right scope of every permission.
    /// </summary>
    private static DictionaryState<StringState, IBaseState> MixedPermissionFile()
    {
        var file = new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.PERMISSIONS);
        file[new StringState("ModuleId")] = new StringState(Constants.Permissions.MODULE_ID);
        var permissions = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
        var index = 1;

        foreach (var name in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            var permission = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
            permission[new StringState("Index")] = new IntState(index++);
            permission[new StringState(Constants.Permissions.SCOPE_ID)] = Members(EmtUser, BothScopesUser);
            permission[new StringState(P.SCOPE_ID)] = Members(WorkstationUser);
            permissions[new StringState(name)] = permission;
        }

        foreach (var name in P.ALL)
        {
            var permission = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
            permission[new StringState("Index")] = new IntState(index++);
            permission[new StringState(P.SCOPE_ID)] = Members(WorkstationUser, BothScopesUser);
            permission[new StringState(Constants.Permissions.SCOPE_ID)] = Members(EmtUser);
            permissions[new StringState(name)] = permission;
        }

        file[new StringState("Permissions")] = permissions;
        return file;
    }

    private static IlpPermissionSource LoadSource(DictionaryState<StringState, IBaseState> file)
    {
        var ilp = new FakeIlp();
        ilp.Put(file);
        var source = new IlpPermissionSource(ilp);
        typeof(IlpPermissionSource).GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(source, null);
        return source;
    }

    [TestMethod]
    public void UT_PERM_REG_01_Emt_permissions_stay_in_the_emt_scope_and_workstation_permissions_use_their_own_scope()
    {
        var source = LoadSource(MixedPermissionFile());

        foreach (var permission in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            Assert.IsTrue(source.TryGetGrantedIds(permission, out var ids), permission);
            CollectionAssert.AreEquivalent(new[] { EmtUser, BothScopesUser }, ids.ToArray(), $"{permission} is read from scope b3c5933c only");
        }

        foreach (var permission in P.ALL)
        {
            Assert.IsTrue(source.TryGetGrantedIds(permission, out var ids), permission);
            CollectionAssert.AreEquivalent(new[] { WorkstationUser, BothScopesUser }, ids.ToArray(), $"{permission} is read from scope c49b8c1b only");
        }

        var permissions = new EmtPermissionService(source);
        Assert.IsFalse(permissions.HasPermission(WorkstationUser, Constants.Permissions.MANAGE_ERRORS), "an id in the workstation scope gives no EMT permission");
        Assert.IsFalse(permissions.HasPermission(EmtUser, P.READ), "an id in the EMT scope gives no workstation permission");
    }

    [TestMethod]
    public void UT_PERM_REG_01_The_existing_emt_file_without_workstation_scope_reads_as_before()
    {
        // the layout of FEATURE-2026-001 (IlpPermissionSourceTests): three permissions in the EMT scope only
        var file = new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.PERMISSIONS);
        var permissions = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
        foreach (var name in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            var permission = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
            permission[new StringState(Constants.Permissions.SCOPE_ID)] = Members(EmtUser);
            permissions[new StringState(name)] = permission;
        }

        file[new StringState("Permissions")] = permissions;
        var source = LoadSource(file);

        foreach (var name in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            Assert.IsTrue(source.TryGetGrantedIds(name, out var ids));
            CollectionAssert.AreEqual(new[] { EmtUser }, ids.ToArray(), name);
        }

        foreach (var name in P.ALL)
        {
            Assert.IsTrue(source.TryGetGrantedIds(name, out var ids), "data is loaded, the permission is just granted to nobody");
            Assert.AreEqual(0, ids.Count, name);
        }
    }

    [TestMethod]
    public void UT_PERM_REG_01_The_scope_table_maps_every_permission()
    {
        foreach (var permission in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            Assert.AreEqual(Constants.Permissions.SCOPE_ID, IlpPermissionSource.GetScopeOf(permission));
        }

        foreach (var permission in P.ALL)
        {
            Assert.AreEqual(P.SCOPE_ID, IlpPermissionSource.GetScopeOf(permission));
        }

        Assert.AreEqual(Constants.Permissions.SCOPE_ID, IlpPermissionSource.GetScopeOf("Unknown-Permission"), "anything else is read from the EMT scope as before");
    }
}
