using FSDEV.FES.Server.Client;
using FSDEV.FES.Server.Client.Sessions;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server;
using FSDEV.MOD.Emt.Emt_Server.Catalog;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using P = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;

namespace FSDEV.MOD.Emt.Emt_Test;

internal class FakeWorkstationStore : IWorkstationStore
{
    public Dictionary<Guid, WorkstationRecord> Records { get; } = new();
    public bool FailWrites { get; set; }
    public int Writes { get; private set; }

    public bool TryEnsureRoots() => true;

    public bool TryLoadAll(out List<WorkstationRecord> records)
    {
        records = Records.Values.Select(record => record.Clone()).ToList();
        return true;
    }

    public bool TryCreate(WorkstationRecord record) => Write(() => Records[record.Id] = record.Clone());

    public bool TryUpdate(WorkstationRecord record) => Write(() => Records[record.Id] = record.Clone());

    public bool TryDelete(Guid workstationId) => Write(() => Records.Remove(workstationId));

    // ---- FEATURE-2026-007: templates ----

    public Dictionary<Guid, WorkstationTemplateRecord> Templates { get; } = new();

    /// <summary>Every call of <see cref="TryApplyTemplateChange"/> (also the failed ones): one call = one change request on ILP.</summary>
    public List<(WorkstationTemplateRecord Template, bool Delete, List<WorkstationRecord> Workstations)> TemplateChanges { get; } = [];

    public bool TryEnsureTemplateRoot() => true;

    public bool TryLoadTemplates(out List<WorkstationTemplateRecord> templates)
    {
        templates = Templates.Values.Select(template => template.Clone()).ToList();
        return true;
    }

    public bool TryCreateTemplate(WorkstationTemplateRecord template) => Write(() => Templates[template.Id] = template.Clone());

    public bool TryApplyTemplateChange(WorkstationTemplateRecord template, bool delete, IReadOnlyList<WorkstationRecord> workstations)
    {
        TemplateChanges.Add((template.Clone(), delete, workstations.Select(workstation => workstation.Clone()).ToList()));
        return Write(() =>
        {
            if (delete)
            {
                _ = Templates.Remove(template.Id);
            }
            else
            {
                Templates[template.Id] = template.Clone();
            }

            foreach (var workstation in workstations)
            {
                Records[workstation.Id] = workstation.Clone();
            }
        });
    }

    private bool Write(Action write)
    {
        Writes++;
        if (FailWrites)
        {
            return false;
        }

        write();
        return true;
    }
}

internal class RecordingWorkstationSender : IWorkstationSender
{
    public List<(Guid WebsocketId, JArray Message)> Sent { get; } = [];
    public HashSet<Guid> Closed { get; } = [];

    public bool TrySendToWebsocket(Guid websocketId, JArray message)
    {
        if (Closed.Contains(websocketId))
        {
            return false;
        }

        Sent.Add((websocketId, message));
        return true;
    }
}

/// <summary>
/// Wires the workstation services with fakes. Users as in 04/08: mgr1 and mgr2 have all four permissions, view1 only Read,
/// op1 only the EMT permission Report-Errors, cr1/ed1/de1 Read plus Create/Edit/Delete, ne1 Edit without Read,
/// u-a is in group "Manager" (no permission), u-b in group "Schichtleiter" (all four through the group).
/// </summary>
internal class WorkstationTestEnvironment
{
    public static readonly Guid Mgr1 = Guid.Parse("b0000000-0000-0000-0000-000000000001");
    public static readonly Guid Mgr2 = Guid.Parse("b0000000-0000-0000-0000-000000000002");
    public static readonly Guid View1 = Guid.Parse("b0000000-0000-0000-0000-000000000003");
    public static readonly Guid Op1 = Guid.Parse("b0000000-0000-0000-0000-000000000004");
    public static readonly Guid Cr1 = Guid.Parse("b0000000-0000-0000-0000-000000000005");
    public static readonly Guid Ed1 = Guid.Parse("b0000000-0000-0000-0000-000000000006");
    public static readonly Guid De1 = Guid.Parse("b0000000-0000-0000-0000-000000000007");
    public static readonly Guid Ne1 = Guid.Parse("b0000000-0000-0000-0000-000000000008");
    public static readonly Guid UserA = Guid.Parse("b0000000-0000-0000-0000-000000000009");
    public static readonly Guid UserB = Guid.Parse("b0000000-0000-0000-0000-00000000000a");
    public static readonly Guid ManagerGroup = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    public static readonly Guid SchichtleiterGroup = Guid.Parse("c0000000-0000-0000-0000-000000000002");

    public static JObject ConfigJson(bool enabled = true) => JObject.Parse($$"""
        {
          "Workstation": {
            "Enabled": {{(enabled ? "true" : "false")}},
            "HallLabels": { "Halle101": "Hall 1", "Halle102": "Hall 2" },
            "FloorLabels": { "Halle101": { "0": "EG" }, "Halle102": { "1": "OG" } }
          }
        }
        """);

    public static WorkstationPosition Hall1Eg => new(100.5, -20, 0, "Halle101", 0, "0–69");
    public static WorkstationPosition Hall2Og => new(1520.5, -830, 70, "Halle102", 1, "70–99");

    public FakeClock Clock { get; } = new();
    public FakePermissionSource Source { get; } = new();
    public FakeWorkstationStore Store { get; } = new();
    public RecordingWorkstationSender Sender { get; } = new();
    public WorkstationSubscriberRegistry Subscribers { get; } = new();
    public WorkstationConfig Config { get; } = WorkstationConfig.TryParse(ConfigJson());
    public FakeCatalogStorage CatalogStorage { get; } = new();

    public EmtPermissionService Permissions { get; private set; } = null!;
    public CatalogStore Catalog { get; private set; } = null!;

    /// <summary>The IdManager series of new workstation codes; null = the code of the request is used (most tests).</summary>
    public IErrorCodeGenerator? CodeGenerator { get; set; }

    /// <summary>The Locations of GroupManager (FEATURE-2026-005); null = none known (most tests). Call <see cref="Build"/> after setting it.</summary>
    public IWorkstationLocationDirectory? Locations { get; set; }
    public WorkstationIndex Index { get; private set; } = null!;

    /// <summary>FEATURE-2026-007: the templates, loaded from <see cref="Store"/> like the workstations.</summary>
    public WorkstationTemplateIndex Templates { get; private set; } = null!;
    public WorkstationService Service { get; private set; } = null!;
    public WorkstationPushService Push { get; private set; } = null!;
    public WorkstationMessageHandler Handler { get; private set; } = null!;
    public List<(Guid Id, WorkstationRecord? Workstation, WorkstationChangeType Type)> Changes { get; } = [];

    public WorkstationTestEnvironment()
    {
        foreach (var (id, name) in new[] { (Mgr1, "mgr1"), (Mgr2, "mgr2"), (View1, "view1"), (Op1, "op1"), (Cr1, "cr1"), (Ed1, "ed1"), (De1, "de1"), (Ne1, "ne1"), (UserA, "u-a"), (UserB, "u-b") })
        {
            Source.Users.Add(new EmtUser(id, name));
        }

        foreach (var permission in P.ALL)
        {
            Source.Grant(permission, Mgr1);
            Source.Grant(permission, Mgr2);
            Source.Grant(permission, SchichtleiterGroup);
        }

        Source.Grant(P.READ, View1);
        Source.Grant(Constants.Permissions.REPORT_ERRORS, Op1);
        Source.Grant(P.READ, Cr1);
        Source.Grant(P.CREATE, Cr1);
        Source.Grant(P.READ, Ed1);
        Source.Grant(P.EDIT, Ed1);
        Source.Grant(P.READ, De1);
        Source.Grant(P.DELETE, De1);
        Source.Grant(P.EDIT, Ne1);
        Source.GroupsOfUser[UserA] = [ManagerGroup];
        Source.GroupsOfUser[UserB] = [SchichtleiterGroup];
        Source.GroupMembers[ManagerGroup] = [UserA];
        Source.GroupMembers[SchichtleiterGroup] = [UserB];

        Build();
    }

    /// <summary>Creates the services again on the same fake storage, like a restart of the module.</summary>
    public void Build()
    {
        Permissions = new EmtPermissionService(Source);
        Index = new WorkstationIndex();
        Assert.IsTrue(Store.TryLoadAll(out var records));
        Index.Load(records);
        Templates = new WorkstationTemplateIndex();
        Assert.IsTrue(Store.TryLoadTemplates(out var templates));
        Templates.Load(templates);
        Catalog = new CatalogStore(CatalogStorage, () => true, _ => false);
        Assert.IsTrue(Catalog.Initialize(Clock.UtcNowMs));
        Service = new WorkstationService(Store, Index, Permissions, Config, Clock, Catalog, CodeGenerator, Locations, Templates);
        Push = new WorkstationPushService(Sender, Subscribers, Service.CanRead, Config, Locations, Service.ResolveTemplateName);
        Service.AddObserver(Push);
        Service.AddObserver(new DelegateObserver((id, workstation, type) => Changes.Add((id, workstation, type))));
        Handler = new WorkstationMessageHandler(Service, Permissions, Subscribers, Config);
    }

    public WorkstationRecord Create(string code, string description = "Picking", WorkstationPosition? position = null, Guid? user = null)
    {
        var result = Service.Create(user ?? Mgr1, Guid.NewGuid().ToString(), new WorkstationInput { Code = code, Description = description, Position = position, PositionSent = position is not null });
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Workstation;
    }

    public static WsMessageContext<EmtSession, EmtWebsocket> CreateContext(Guid userId, Guid websocketId, params JObject[] messages)
    {
        var session = EmtSession.CreateSession(new Session(Guid.NewGuid(), userId, "test"));
        var websocket = new EmtWebsocket();
        websocket.InitializeWebsocket(session.SessionId, websocketId);
        return new WsMessageContext<EmtSession, EmtWebsocket>(session, websocket, new JArray(messages));
    }

    public static JObject Request(string function, JToken token, params (string Key, JToken? Value)[] fields)
    {
        var message = new JObject { ["ID"] = Constants.Frontend.EMT_GUID, [function] = token };
        foreach (var (key, value) in fields)
        {
            message[key] = value ?? JValue.CreateNull();
        }

        return message;
    }

    /// <summary>Sends one message through the workstation handler and returns its responses.</summary>
    public List<JObject> Send(Guid userId, JObject message, Guid? websocketId = null)
    {
        var context = CreateContext(userId, websocketId ?? Guid.NewGuid(), message);
        Handler.HandleMessage(context);
        return context.ResponseQueue.Select(response => (JObject)response[0]).ToList();
    }

    public JObject SendSingle(Guid userId, JObject message, Guid? websocketId = null) => Send(userId, message, websocketId).Single();
}

internal class DelegateObserver(Action<Guid, WorkstationRecord?, WorkstationChangeType> onChanged) : IWorkstationObserver
{
    public void OnWorkstationChanged(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType) => onChanged(workstationId, workstation, changeType);
}

[TestClass]
public class WorkstationServiceTests
{
    private static WorkstationInput Input(string? code = "WS-PICK-07") => new() { Code = code };

    [TestMethod]
    public void UT_WS_01_Create_defaults_to_active()
    {
        var env = new WorkstationTestEnvironment();

        var result = env.Service.Create(WorkstationTestEnvironment.Mgr1, "r1", Input());

        Assert.IsTrue(result.Successful, result.Reason);
        var workstation = result.Value!.Workstation;
        Assert.IsTrue(workstation.Active);
        Assert.IsFalse(result.Value.Duplicate);
    }

    [TestMethod]
    public void UT_WS_02_Create_without_position_has_no_position_and_the_audit_comes_from_the_session()
    {
        var env = new WorkstationTestEnvironment();

        var result = env.Service.Create(WorkstationTestEnvironment.Mgr1, "r1", Input() with { Description = "Ca sáng" });

        Assert.IsTrue(result.Successful, result.Reason);
        var workstation = result.Value!.Workstation;
        Assert.IsNull(workstation.Position);
        Assert.AreEqual(string.Empty, env.Config.GetHallFloorLabel(workstation.Position));
        Assert.AreEqual(WorkstationTestEnvironment.Mgr1, workstation.CreatedBy);
        Assert.AreEqual("mgr1", workstation.CreatedByName);
        Assert.AreEqual(env.Clock.UtcNowMs, workstation.CreatedAt);
        Assert.AreEqual("mgr1", workstation.ChangedByName);
        Assert.AreEqual(1L, workstation.Version);
        Assert.AreEqual("Ca sáng", workstation.Description);
        Assert.IsTrue(env.Store.Records.ContainsKey(workstation.Id), "written to the store");
        Assert.AreEqual(WorkstationChangeType.Created, env.Changes.Single().Type);
    }

    [TestMethod]
    public void UT_WS_03_Update_changes_the_description_and_the_last_editor()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", "Picking 1");
        env.Clock.UtcNowMs += 60_000;

        var result = env.Service.Update(WorkstationTestEnvironment.Mgr2, "u1", created.Id, created.Version, new WorkstationInput { Description = "Picking 1 – Nord" });

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual("Picking 1 – Nord", result.Value!.Description);
        Assert.AreEqual("mgr2", result.Value.ChangedByName);
        Assert.AreEqual(WorkstationTestEnvironment.Mgr2, result.Value.ChangedBy);
        Assert.AreEqual(env.Clock.UtcNowMs, result.Value.ChangedAt);
        Assert.AreEqual("mgr1", result.Value.CreatedByName, "the creation audit does not change");
        Assert.AreEqual(2L, result.Value.Version);
        Assert.IsTrue(env.Service.Get(WorkstationTestEnvironment.View1, created.Id).Value!.Description.EndsWith("Nord"));
    }

    [TestMethod]
    public void UT_WS_04_The_code_cannot_be_changed()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var changed = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, created.Version, new WorkstationInput { Code = "WS-PICK-99", Description = "x" });
        Assert.AreEqual(Reasons.CODE_IMMUTABLE, changed.Reason);
        Assert.AreEqual("WS-PICK-01", env.Index.GetAll().Single().Code);

        var same = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u2", created.Id, created.Version, new WorkstationInput { Code = "WS-PICK-01", Description = "x" });
        Assert.IsTrue(same.Successful, "sending the unchanged code is allowed");
    }

    [TestMethod]
    public void UT_WS_06_A_position_is_stored_and_read_back_with_the_labels_of_the_config()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-QC-03", "QC 3");

        var result = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Position = WorkstationTestEnvironment.Hall2Og, PositionSent = true });

        Assert.IsTrue(result.Successful, result.Reason);
        env.Build();
        var reloaded = env.Service.Get(WorkstationTestEnvironment.View1, created.Id).Value!;
        Assert.AreEqual(WorkstationTestEnvironment.Hall2Og, reloaded.Position);
        var json = reloaded.ToSummaryJson(env.Config);
        Assert.AreEqual(reloaded.Name, json["Name"]!.Value<string>(), "the summary carries the name (column of the table)");
        Assert.IsNull(json["HallLabel"], "no hall / floor any more");
        Assert.AreEqual(70, json["Position"]!["Z"]!.Value<int>());
        Assert.AreEqual("Halle102", json["Position"]!["Hall"]!.Value<string>());
    }

    [TestMethod]
    public void UT_WS_07b_Summary_json_lists_the_error_code_ids()
    {
        var id = Guid.NewGuid();
        var record = new WorkstationRecord { Id = Guid.NewGuid(), Code = "WS-1", ErrorCodeIds = [id] };
        var env = new WorkstationTestEnvironment();

        var json = record.ToSummaryJson(env.Config);

        CollectionAssert.AreEqual(new[] { id.ToString() }, json["ErrorCodeIds"]!.Values<string>().ToArray());
    }

    [TestMethod]
    public void UT_WS_07_Removing_the_position_empties_the_labels_and_setting_it_again_shows_the_new_ones()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", position: WorkstationTestEnvironment.Hall1Eg);

        var removed = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Position = null, PositionSent = true });
        Assert.IsTrue(removed.Successful, removed.Reason);
        Assert.IsNull(removed.Value!.Position);
        Assert.AreEqual(string.Empty, env.Config.GetHallFloorLabel(removed.Value.Position));

        var placed = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u2", created.Id, 2, new WorkstationInput { Position = WorkstationTestEnvironment.Hall1Eg with { X = 300 }, PositionSent = true });
        Assert.IsTrue(placed.Successful, placed.Reason);
        Assert.AreEqual("Hall 1 / EG", env.Config.GetHallFloorLabel(placed.Value!.Position));
        Assert.AreEqual(3, env.Changes.Count(change => change.Type != WorkstationChangeType.Deleted));
        Assert.AreEqual(2, env.Changes.Count(change => change.Type == WorkstationChangeType.Updated), "both changes are pushed as Updated");
    }

    [TestMethod]
    public void UT_WS_07_An_update_without_Position_keeps_the_position()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", position: WorkstationTestEnvironment.Hall1Eg);

        var result = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Description = "renamed" });

        Assert.AreEqual(WorkstationTestEnvironment.Hall1Eg, result.Value!.Position);
    }

    [TestMethod]
    public void UT_WS_08_Active_can_be_switched_off_and_on_without_losing_data()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", position: WorkstationTestEnvironment.Hall1Eg);

        var off = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Active = false });
        Assert.IsFalse(off.Value!.Active);
        Assert.AreEqual(WorkstationTestEnvironment.Hall1Eg, off.Value.Position);

        var on = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u2", created.Id, 2, new WorkstationInput { Active = true });
        Assert.IsTrue(on.Value!.Active);
        Assert.AreEqual(WorkstationTestEnvironment.Hall1Eg, on.Value.Position);
        Assert.AreEqual(created.Description, on.Value.Description);
    }

    [TestMethod]
    public void UT_WS_09_Delete_removes_the_workstation_and_the_code_can_be_used_again()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var deleted = env.Service.Delete(WorkstationTestEnvironment.Mgr1, created.Id);

        Assert.IsTrue(deleted.Successful, deleted.Reason);
        Assert.IsFalse(env.Store.Records.ContainsKey(created.Id));
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.Get(WorkstationTestEnvironment.Mgr1, created.Id).Reason);
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.Delete(WorkstationTestEnvironment.Mgr1, created.Id).Reason);
        var again = env.Create("WS-PICK-01");
        Assert.AreNotEqual(created.Id, again.Id);
    }

    [TestMethod]
    public void UT_WS_10_Details_are_saved_and_visible_to_a_reader()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var result = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Description = "Ca sáng" });
        Assert.IsTrue(result.Successful);

        var detail = env.Service.Get(WorkstationTestEnvironment.View1, created.Id).Value!.ToDetailJson(env.Config);
        Assert.AreEqual("Ca sáng", detail["Description"]!.Value<string>());
    }

    [TestMethod]
    public void UT_WS_11_The_last_editor_is_the_session_user_not_a_payload_field()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var response = env.SendSingle(WorkstationTestEnvironment.Mgr2, WorkstationTestEnvironment.Request(WorkstationConstants.Requests.UPDATE, "u1",
            ("WorkstationId", created.Id.ToString()), ("ExpectedVersion", 1), ("Description", "x"), ("ChangedBy", WorkstationTestEnvironment.Mgr1.ToString()), ("ChangedByName", "mgr1")));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual("mgr2", response["Workstation"]!["ChangedByName"]!.Value<string>());
        Assert.AreEqual(WorkstationTestEnvironment.Mgr2.ToString(), response["Workstation"]!["ChangedBy"]!.Value<string>());
    }

    [TestMethod]
    public void UT_WS_12_A_deleted_workstation_is_not_found_and_cannot_be_saved()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");
        Assert.IsTrue(env.Service.Delete(WorkstationTestEnvironment.Mgr1, created.Id).Successful);

        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.Get(WorkstationTestEnvironment.View1, created.Id).Reason);
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.Update(WorkstationTestEnvironment.Mgr2, "u1", created.Id, 1, new WorkstationInput { Description = "x" }).Reason);
        Assert.AreEqual(WorkstationChangeType.Deleted, env.Changes.Last().Type);
        Assert.IsNull(env.Changes.Last().Workstation);
    }

    [TestMethod]
    public void UT_WS_13_The_snapshot_of_an_empty_site_is_empty()
    {
        var env = new WorkstationTestEnvironment();

        var snapshot = env.Service.GetSnapshot(WorkstationTestEnvironment.View1);

        Assert.IsTrue(snapshot.Successful);
        Assert.AreEqual(0, snapshot.Value!.Workstations.Count);
    }

    [TestMethod]
    public void UT_WS_13b_Create_and_update_work_with_the_code_only_when_the_site_has_no_drawing()
    {
        var env = new WorkstationTestEnvironment();

        var created = env.Service.Create(WorkstationTestEnvironment.Mgr1, "r1", new WorkstationInput { Code = "WS-PICK-11" });
        Assert.IsTrue(created.Successful, created.Reason);

        var updated = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Value!.Workstation.Id, 1, new WorkstationInput { Description = "Picking 11b" });
        Assert.IsTrue(updated.Successful, updated.Reason);
        Assert.IsNull(updated.Value!.Position);
    }

    [TestMethod]
    public void UT_WS_14_Moving_to_another_hall_changes_the_labels_and_is_pushed()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", position: WorkstationTestEnvironment.Hall1Eg);
        Assert.AreEqual("Hall 1 / EG", env.Config.GetHallFloorLabel(created.Position));

        var moved = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Position = WorkstationTestEnvironment.Hall2Og, PositionSent = true });
        Assert.AreEqual("Hall 2 / OG", env.Config.GetHallFloorLabel(moved.Value!.Position));
        Assert.AreEqual(WorkstationChangeType.Updated, env.Changes.Last().Type);
        Assert.AreEqual("Halle102", env.Changes.Last().Workstation!.Position!.Hall);

        var removed = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u2", created.Id, 2, new WorkstationInput { Position = null, PositionSent = true });
        Assert.AreEqual(string.Empty, env.Config.GetHallLabel(removed.Value!.Position));
        Assert.AreEqual(string.Empty, env.Config.GetFloorLabel(removed.Value.Position));
    }

    [TestMethod]
    public void UT_WS_A_failed_ilp_write_is_unavailable_and_changes_nothing()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");
        var changesBefore = env.Changes.Count;
        env.Store.FailWrites = true;

        Assert.AreEqual(Reasons.UNAVAILABLE, env.Service.Create(WorkstationTestEnvironment.Mgr1, "r2", Input("WS-PICK-02")).Reason);
        Assert.AreEqual(Reasons.UNAVAILABLE, env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Description = "x" }).Reason);
        Assert.AreEqual(Reasons.UNAVAILABLE, env.Service.Delete(WorkstationTestEnvironment.Mgr1, created.Id).Reason);

        Assert.AreEqual(1, env.Index.Count);
        Assert.AreEqual("Picking", env.Index.GetAll().Single().Description);
        Assert.AreEqual(1L, env.Index.GetAll().Single().Version);
        Assert.AreEqual(changesBefore, env.Changes.Count, "nothing is pushed");
    }

    // ---- concurrency and idempotency ----

    [TestMethod]
    public void UT_CONC_01_A_save_based_on_an_old_version_is_rejected_with_the_name_of_the_other_editor()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var first = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u-mgr1", created.Id, 1, new WorkstationInput { Description = "A" });
        var second = env.Service.Update(WorkstationTestEnvironment.Mgr2, "u-mgr2", created.Id, 1, new WorkstationInput { Description = "B" });

        Assert.IsTrue(first.Successful);
        Assert.AreEqual(Reasons.CONFLICT, second.Reason);
        Assert.AreEqual("mgr1", second.ConflictByName);
        Assert.AreEqual("A", env.Index.GetAll().Single().Description);
    }

    [TestMethod]
    public void UT_CONC_02_Parallel_updates_with_the_same_version_save_exactly_once()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");

        var results = Enumerable.Range(0, 8).AsParallel().Select(i => env.Service.Update(WorkstationTestEnvironment.Mgr1, $"u{i}", created.Id, 1, new WorkstationInput { Description = $"N{i}" })).ToList();

        Assert.AreEqual(1, results.Count(result => result.Successful));
        Assert.AreEqual(7, results.Count(result => result.Reason == Reasons.CONFLICT));
        Assert.AreEqual(2L, env.Index.GetAll().Single().Version);
    }

    [TestMethod]
    public void UT_IDEM_01_A_resent_create_returns_the_same_workstation_as_duplicate()
    {
        var env = new WorkstationTestEnvironment();

        var first = env.Service.Create(WorkstationTestEnvironment.Mgr1, "client-1", Input("WS-PICK-10"));
        var resent = env.Service.Create(WorkstationTestEnvironment.Mgr1, "client-1", Input("WS-PICK-10"));

        Assert.IsTrue(first.Successful);
        Assert.IsTrue(resent.Successful, resent.Reason);
        Assert.IsTrue(resent.Value!.Duplicate);
        Assert.AreEqual(first.Value!.Workstation.Id, resent.Value.Workstation.Id);
        Assert.AreEqual(1, env.Index.Count);
        Assert.AreEqual(1, env.Store.Writes);

        env.Build();
        var afterRestart = env.Service.Create(WorkstationTestEnvironment.Mgr1, "client-1", Input("WS-PICK-10"));
        Assert.IsTrue(afterRestart.Value!.Duplicate, "the request ids are rebuilt from ILP after a restart");
    }

    [TestMethod]
    public void UT_IDEM_01_Parallel_creates_with_the_same_request_id_create_one_workstation()
    {
        var env = new WorkstationTestEnvironment();

        var results = Enumerable.Range(0, 8).AsParallel().Select(_ => env.Service.Create(WorkstationTestEnvironment.Mgr1, "same", Input("WS-PICK-10"))).ToList();

        Assert.IsTrue(results.All(result => result.Successful));
        Assert.AreEqual(1, results.Count(result => !result.Value!.Duplicate));
        Assert.AreEqual(1, env.Index.Count);
    }

    [TestMethod]
    public void UT_IDEM_02_A_resent_update_is_not_written_twice()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01");
        var writes = env.Store.Writes;

        var first = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Description = "A" });
        var resent = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, 1, new WorkstationInput { Description = "A" });

        Assert.IsTrue(first.Successful);
        Assert.IsTrue(resent.Successful, "the resent request is answered with the current workstation, not with a conflict");
        Assert.AreEqual(2L, resent.Value!.Version);
        Assert.AreEqual(writes + 1, env.Store.Writes);
    }

    /// <summary>
    /// The observers are told inside the write lock: a delete that starts while an update is still being reported waits for it, so the
    /// table and the pushes never get "Deleted" before "Updated" (that would bring a deleted workstation back as a ghost row).
    /// </summary>
    [TestMethod]
    public void UT_WS_15_A_delete_during_the_report_of_an_update_waits_and_is_reported_after_it()
    {
        var env = new WorkstationTestEnvironment();
        var created = env.Create("WS-PICK-01", "Picking 1");
        Task<WorkstationOperationResult<Guid>>? delete = null;
        var deleteFinishedDuringReport = false;
        env.Service.AddObserver(new DelegateObserver((id, _, type) =>
        {
            if (type != WorkstationChangeType.Updated)
            {
                return;
            }

            // another user deletes the workstation while the update is still being reported
            delete = Task.Run(() => env.Service.Delete(WorkstationTestEnvironment.Mgr2, id));
            deleteFinishedDuringReport = delete.Wait(TimeSpan.FromMilliseconds(300));
        }));

        var updated = env.Service.Update(WorkstationTestEnvironment.Mgr1, "u1", created.Id, created.Version, new WorkstationInput { Description = "Picking 1 – Nord" });

        Assert.IsTrue(updated.Successful, updated.Reason);
        Assert.IsFalse(deleteFinishedDuringReport, "the delete waits until the update was reported");
        Assert.IsNotNull(delete);
        Assert.IsTrue(delete!.Wait(TimeSpan.FromSeconds(5)), "the delete runs once the update released the lock");
        Assert.IsTrue(delete.Result.Successful, delete.Result.Reason);
        CollectionAssert.AreEqual(
            new[] { WorkstationChangeType.Created, WorkstationChangeType.Updated, WorkstationChangeType.Deleted },
            env.Changes.Select(change => change.Type).ToArray());
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.Get(WorkstationTestEnvironment.View1, created.Id).Reason);
    }
}
