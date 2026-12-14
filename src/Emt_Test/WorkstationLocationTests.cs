using FSDEV.ILP.Intralogistikplattform.SystemState.StateChanges.Changes;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>The Locations of GroupManager as seen by the workstation part, without GroupManager.</summary>
internal class FakeLocationDirectory : IWorkstationLocationDirectory
{
    public List<WorkstationLocation> Locations { get; } = [];
    public bool Available { get; set; } = true;
    public int Reads { get; private set; }

    public bool TryGetLocations(out IReadOnlyList<WorkstationLocation> locations)
    {
        Reads++;
        locations = Available ? Locations.ToList() : [];
        return Available;
    }
}

/// <summary>The seam of <see cref="GroupManagerLocationDirectory"/>: what the GroupManager client would answer.</summary>
internal class FakeGroupManagerSource : IGroupManagerLocationSource
{
    public List<WorkstationLocation> Locations { get; } = [];
    public bool Fail { get; set; }
    public bool Throw { get; set; }
    public int Reads { get; private set; }

    public bool TryRead(out List<WorkstationLocation> locations, out string errorMessage)
    {
        Reads++;
        if (Throw)
        {
            throw new InvalidOperationException("broken");
        }

        locations = Fail ? [] : [.. Locations];
        errorMessage = Fail ? "INVALID_PROPERTY_ID" : string.Empty;
        return !Fail;
    }
}

/// <summary>
/// FEATURE-2026-005: a workstation refers to a location of GroupManager by id (like Device.LocationId of DeviceManager). The name is looked
/// up when the workstation is read; a newly set id has to exist in GroupManager.
/// </summary>
[TestClass]
public class WorkstationLocationTests
{
    private static readonly Guid HallA = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    private static readonly Guid HallB = Guid.Parse("a0000000-0000-0000-0000-00000000000b");
    private static readonly Guid Office = Guid.Parse("a0000000-0000-0000-0000-00000000000c");
    private static readonly Guid Unknown = Guid.Parse("a0000000-0000-0000-0000-0000000000ff");

    private static (Env Env, FakeLocationDirectory Locations) CreateEnv()
    {
        var locations = new FakeLocationDirectory();
        locations.Locations.Add(new WorkstationLocation(HallB, "hall B"));
        locations.Locations.Add(new WorkstationLocation(HallA, "Hall A"));
        locations.Locations.Add(new WorkstationLocation(Office, "Office"));
        var env = new Env { Locations = locations };
        env.Build();
        return (env, locations);
    }

    private static WorkstationRecord CreateWithLocation(Env env, string code, Guid? location)
    {
        var result = env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(), new WorkstationInput { Code = code, LocationSent = true, LocationId = location });
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Workstation;
    }

    private static JObject DetailOf(Env env, Guid workstationId) =>
        (JObject)env.SendSingle(Env.View1, Env.Request(Requests.GET, workstationId.ToString()))["Workstation"]!;

    private static void AssertLocationError(IReadOnlyList<ValidationError> errors, string messageKey)
    {
        Assert.AreEqual(1, errors.Count, string.Join(", ", errors));
        Assert.AreEqual(Fields.LOCATION_ID, errors[0].Field);
        Assert.AreEqual(messageKey, errors[0].MessageKey);
    }

    // ---- create / update ----

    [TestMethod]
    public void UT_LOC_01_Create_with_a_location_of_GroupManager_stores_the_id_and_shows_the_name()
    {
        var (env, _) = CreateEnv();

        var created = CreateWithLocation(env, "WS-PICK-01", HallA);

        Assert.AreEqual(HallA, created.LocationId);
        Assert.AreEqual(HallA, env.Store.Records[created.Id].LocationId, "written to the store");
        var detail = DetailOf(env, created.Id);
        Assert.AreEqual(HallA.ToString(), detail[Fields.LOCATION_ID]!.Value<string>());
        Assert.AreEqual("Hall A", detail[Fields.LOCATION_NAME]!.Value<string>());
    }

    [TestMethod]
    public void UT_LOC_01_Create_through_the_handler_reads_LocationId_and_an_empty_value_is_no_location()
    {
        var (env, _) = CreateEnv();

        var withLocation = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-1"), (Fields.LOCATION_ID, HallB.ToString())));
        Assert.IsTrue(withLocation["Successful"]!.Value<bool>(), withLocation.ToString());
        Assert.AreEqual("hall B", withLocation["Workstation"]![Fields.LOCATION_NAME]!.Value<string>());

        foreach (var (token, value) in new (string Token, JToken? Value)[] { ("c2", null), ("c3", ""), ("c4", Guid.Empty.ToString()) })
        {
            var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, token, (Fields.CODE, $"WS-{token}"), (Fields.LOCATION_ID, value)));
            Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
            Assert.AreEqual(JTokenType.Null, response["Workstation"]![Fields.LOCATION_ID]!.Type, token);
            Assert.AreEqual(string.Empty, response["Workstation"]![Fields.LOCATION_NAME]!.Value<string>(), token);
        }

        var without = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c5", (Fields.CODE, "WS-5")));
        Assert.IsTrue(without["Successful"]!.Value<bool>(), without.ToString());
        Assert.AreEqual(JTokenType.Null, without["Workstation"]![Fields.LOCATION_ID]!.Type, "the field is optional");
    }

    [TestMethod]
    public void UT_LOC_01_An_update_through_the_handler_without_LocationId_keeps_the_location()
    {
        var (env, _) = CreateEnv();
        var created = CreateWithLocation(env, "WS-KEEP", HallA);

        var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u1",
            (Fields.WORKSTATION_ID, created.Id.ToString()), (Fields.EXPECTED_VERSION, created.Version), (Fields.DESCRIPTION, "changed")));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.AreEqual("changed", response["Workstation"]![Fields.DESCRIPTION]!.Value<string>());
        Assert.AreEqual(HallA.ToString(), response["Workstation"]![Fields.LOCATION_ID]!.Value<string>(), "optional: not sent = kept");
        Assert.AreEqual(HallA, env.Store.Records[created.Id].LocationId);
    }

    [TestMethod]
    public void UT_LOC_02_Update_sets_and_changes_the_location()
    {
        var (env, _) = CreateEnv();
        var created = CreateWithLocation(env, "WS-PICK-01", null);

        var set = env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { LocationSent = true, LocationId = HallA });
        Assert.IsTrue(set.Successful, set.Reason);
        Assert.AreEqual(HallA, set.Value!.LocationId);

        var changed = env.Service.Update(Env.Mgr1, "u2", created.Id, 2, new WorkstationInput { LocationSent = true, LocationId = Office });
        Assert.IsTrue(changed.Successful, changed.Reason);
        Assert.AreEqual(Office, env.Store.Records[created.Id].LocationId);
    }

    [TestMethod]
    public void UT_LOC_03_An_id_that_is_not_a_location_of_GroupManager_is_rejected()
    {
        var (env, _) = CreateEnv();

        var create = env.Service.Create(Env.Mgr1, "c1", new WorkstationInput { Code = "WS-1", LocationSent = true, LocationId = Unknown });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, create.Reason);
        AssertLocationError(create.ValidationErrors, Keys.LOCATION_NOT_FOUND);
        Assert.AreEqual(0, env.Index.Count, "nothing created");

        var created = CreateWithLocation(env, "WS-2", HallA);
        var update = env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { LocationSent = true, LocationId = Unknown });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, update.Reason);
        AssertLocationError(update.ValidationErrors, Keys.LOCATION_NOT_FOUND);
        Assert.AreEqual(HallA, env.Store.Records[created.Id].LocationId, "unchanged");

        var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u2", (Fields.WORKSTATION_ID, created.Id.ToString()), (Fields.EXPECTED_VERSION, 1), (Fields.LOCATION_ID, Unknown.ToString())));
        Assert.AreEqual(Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>());
        Assert.AreEqual(Fields.LOCATION_ID, response["ValidationErrors"]![0]!["Field"]!.Value<string>());
        Assert.AreEqual(Keys.LOCATION_NOT_FOUND, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
    }

    [TestMethod]
    public void UT_LOC_03_A_LocationId_that_is_not_a_guid_is_an_invalid_payload()
    {
        var (env, _) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", HallA);

        foreach (var value in new JToken[] { "hall-a", 42, new JObject() })
        {
            var create = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, Guid.NewGuid().ToString(), (Fields.CODE, "WS-X"), (Fields.LOCATION_ID, value)));
            Assert.AreEqual(Reasons.VALIDATION_FAILED, create["Reason"]!.Value<string>(), value.ToString());
            Assert.AreEqual(Fields.LOCATION_ID, create["ValidationErrors"]![0]!["Field"]!.Value<string>());
            Assert.AreEqual(ValidationKeys.INVALID, create["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());

            var update = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, Guid.NewGuid().ToString(), (Fields.WORKSTATION_ID, created.Id.ToString()), (Fields.EXPECTED_VERSION, 1), (Fields.LOCATION_ID, value)));
            Assert.AreEqual(Reasons.VALIDATION_FAILED, update["Reason"]!.Value<string>(), value.ToString());
            Assert.AreEqual(Fields.LOCATION_ID, update["ValidationErrors"]![0]!["Field"]!.Value<string>());
        }

        Assert.AreEqual(1, env.Index.Count);
        Assert.AreEqual(HallA, env.Store.Records[created.Id].LocationId);
    }

    [TestMethod]
    public void UT_LOC_04_GroupManager_unavailable_rejects_a_new_location_but_keeps_saving_the_old_one()
    {
        var (env, locations) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", HallA);
        locations.Available = false;

        var create = env.Service.Create(Env.Mgr1, "c2", new WorkstationInput { Code = "WS-2", LocationSent = true, LocationId = HallB });
        Assert.AreEqual(Reasons.VALIDATION_FAILED, create.Reason);
        AssertLocationError(create.ValidationErrors, Keys.LOCATION_UNAVAILABLE);

        var change = env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { LocationSent = true, LocationId = HallB });
        AssertLocationError(change.ValidationErrors, Keys.LOCATION_UNAVAILABLE);

        var keepNotSent = env.Service.Update(Env.Mgr1, "u2", created.Id, 1, new WorkstationInput { Description = "other" });
        Assert.IsTrue(keepNotSent.Successful, keepNotSent.Reason);
        Assert.AreEqual(HallA, keepNotSent.Value!.LocationId);

        var keepSent = env.Service.Update(Env.Mgr1, "u3", created.Id, 2, new WorkstationInput { Description = "again", LocationSent = true, LocationId = HallA });
        Assert.IsTrue(keepSent.Successful, keepSent.Reason);

        var cleared = env.Service.Update(Env.Mgr1, "u4", created.Id, 3, new WorkstationInput { LocationSent = true, LocationId = null });
        Assert.IsTrue(cleared.Successful, "removing the location is never checked");
        Assert.IsNull(cleared.Value!.LocationId);

        var noLocation = env.Service.Create(Env.Mgr1, "c3", new WorkstationInput { Code = "WS-3" });
        Assert.IsTrue(noLocation.Successful, "without a location GroupManager is not needed");
    }

    [TestMethod]
    public void UT_LOC_04_The_id_of_a_location_deleted_in_GroupManager_is_kept_on_save()
    {
        var (env, locations) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", Office);
        locations.Locations.RemoveAll(location => location.Id == Office);

        var saved = env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { Name = "renamed", LocationSent = true, LocationId = Office });

        Assert.IsTrue(saved.Successful, saved.Reason);
        Assert.AreEqual(Office, saved.Value!.LocationId);
    }

    [TestMethod]
    public void UT_LOC_04_Without_a_directory_a_new_location_is_unavailable()
    {
        var env = new Env();

        var create = env.Service.Create(Env.Mgr1, "c1", new WorkstationInput { Code = "WS-1", LocationSent = true, LocationId = HallA });

        AssertLocationError(create.ValidationErrors, Keys.LOCATION_UNAVAILABLE);
    }

    [TestMethod]
    public void UT_LOC_05_Update_without_the_key_keeps_the_location_null_or_empty_removes_it()
    {
        var (env, _) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", HallA);
        var id = created.Id.ToString();

        var kept = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u1", (Fields.WORKSTATION_ID, id), (Fields.EXPECTED_VERSION, 1), (Fields.DESCRIPTION, "new")));
        Assert.IsTrue(kept["Successful"]!.Value<bool>(), kept.ToString());
        Assert.AreEqual(HallA.ToString(), kept["Workstation"]![Fields.LOCATION_ID]!.Value<string>(), "an older frontend does not lose the location");
        Assert.AreEqual(HallA, env.Store.Records[created.Id].LocationId);

        var removed = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u2", (Fields.WORKSTATION_ID, id), (Fields.EXPECTED_VERSION, 2), (Fields.LOCATION_ID, null)));
        Assert.IsTrue(removed["Successful"]!.Value<bool>(), removed.ToString());
        Assert.AreEqual(JTokenType.Null, removed["Workstation"]![Fields.LOCATION_ID]!.Type);
        Assert.IsNull(env.Store.Records[created.Id].LocationId);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u3", created.Id, 3, new WorkstationInput { LocationSent = true, LocationId = HallB }).Successful);
        var emptied = env.SendSingle(Env.Mgr1, Env.Request(Requests.UPDATE, "u4", (Fields.WORKSTATION_ID, id), (Fields.EXPECTED_VERSION, 4), (Fields.LOCATION_ID, "")));
        Assert.IsTrue(emptied["Successful"]!.Value<bool>(), emptied.ToString());
        Assert.IsNull(env.Store.Records[created.Id].LocationId, "'' removes it as well");
    }

    // ---- store ----

    [TestMethod]
    public void UT_LOC_06_A_record_written_before_the_location_existed_has_none()
    {
        var record = new WorkstationRecord { Id = Guid.NewGuid(), Code = "WS-1", CodeKey = "WS-1", CreatedBy = Env.Mgr1, ChangedBy = Env.Mgr1, Version = 1 };
        var state = WorkstationIlpMapper.ToIlpState(record);
        _ = state.Remove(new StringState("LocationId"), out _);

        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
        Assert.IsNull(parsed.LocationId);

        state[new StringState("LocationId")] = new StringState("not an id");
        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out parsed), "a broken value does not lose the workstation");
        Assert.IsNull(parsed.LocationId);
    }

    [TestMethod]
    public void UT_LOC_06_The_location_is_written_to_ilp_and_read_back_through_the_store()
    {
        var record = new WorkstationRecord { Id = Guid.NewGuid(), Code = "WS-1", CodeKey = "WS-1", CreatedBy = Env.Mgr1, ChangedBy = Env.Mgr1, Version = 1, LocationId = HallA };
        var ilp = new FakeIlp();
        var store = new IlpWorkstationStore(ilp);

        Assert.IsTrue(store.TryCreate(record));
        var written = ilp.Sent.Single().Changes.OfType<CreateState>().Single(change => change.FutureState.Key == $"Emt/Workstations/{record.Id}/LocationId").FutureState;
        Assert.AreEqual(HallA.ToString(), ((StringState)written).Value, "only the id is stored");
        Assert.IsFalse(ilp.Sent.Single().Changes.OfType<CreateState>().Any(change => change.FutureState.Key.EndsWith("/LocationName", StringComparison.Ordinal)), "no name is stored");

        var workstations = new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.WORKSTATIONS)
        {
            [new StringState(record.Id.ToString())] = WorkstationIlpMapper.ToIlpState(record),
        };
        ilp.Put(workstations);
        Assert.IsTrue(store.TryLoadAll(out var loaded));
        Assert.AreEqual(HallA, loaded.Single().LocationId);

        // changed and removed: only the key LocationId (and the audit) changes
        ilp.Sent.Clear();
        ilp.Put(WorkstationIlpMapper.ToIlpState(record));
        var changed = record.Clone();
        changed.LocationId = null;
        Assert.IsTrue(store.TryUpdate(changed));
        var change = ilp.Sent.Single().Changes.OfType<ChangeState>().Single(item => item.FutureState.Key.EndsWith("/LocationId", StringComparison.Ordinal));
        Assert.AreEqual(string.Empty, ((StringState)change.FutureState).Value);
    }

    [TestMethod]
    public void UT_LOC_06_Clone_copies_the_location()
    {
        var record = new WorkstationRecord { Id = Guid.NewGuid(), LocationId = HallB };

        Assert.AreEqual(HallB, record.Clone().LocationId);
    }

    // ---- options ----

    [TestMethod]
    public void UT_LOC_07_Options_list_the_locations_sorted_by_name()
    {
        var (env, _) = CreateEnv();

        var response = env.SendSingle(Env.View1, Env.Request(Requests.GET_OPTIONS, "o1"));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.IsTrue(response["LocationsAvailable"]!.Value<bool>());
        var locations = ((JArray)response["Locations"]!).Cast<JObject>().ToList();
        CollectionAssert.AreEqual(new[] { "Hall A", "hall B", "Office" }, locations.Select(location => location["Name"]!.Value<string>()).ToArray(), "by name, ignoring the case");
        CollectionAssert.AreEqual(new[] { HallA.ToString(), HallB.ToString(), Office.ToString() }, locations.Select(location => location[Fields.LOCATION_ID]!.Value<string>()).ToArray());
    }

    [TestMethod]
    public void UT_LOC_07_Options_without_GroupManager_have_no_locations_and_the_rest_is_answered()
    {
        var (env, locations) = CreateEnv();
        locations.Available = false;

        var response = env.SendSingle(Env.View1, Env.Request(Requests.GET_OPTIONS, "o1"));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        Assert.IsFalse(response["LocationsAvailable"]!.Value<bool>());
        Assert.AreEqual(0, ((JArray)response["Locations"]!).Count);
        Assert.AreEqual(env.Source.Users.Count, ((JArray)response["Users"]!).Count, "the users are still there");
        Assert.IsInstanceOfType<JArray>(response["ErrorCodes"]);

        var noDirectory = new Env().SendSingle(Env.View1, Env.Request(Requests.GET_OPTIONS, "o2"));
        Assert.IsFalse(noDirectory["LocationsAvailable"]!.Value<bool>());
        Assert.AreEqual(0, ((JArray)noDirectory["Locations"]!).Count);
    }

    // ---- history ----

    [TestMethod]
    public void UT_LOC_08_The_history_records_the_location_by_name()
    {
        var (env, locations) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", null);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { LocationSent = true, LocationId = HallA }).Successful);
        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u2", created.Id, 2, new WorkstationInput { LocationSent = true, LocationId = HallB }).Successful);
        locations.Locations.RemoveAll(location => location.Id == HallB);
        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u3", created.Id, 3, new WorkstationInput { LocationSent = true, LocationId = null }).Successful);

        var changes = env.Store.Records[created.Id].History
            .Where(entry => entry.Type == WorkstationHistoryType.Changes)
            .Select(entry => entry.Changes.Single(change => change.FieldName == WorkstationConstants.History.LOCATION))
            .ToList();
        Assert.AreEqual(3, changes.Count);
        Assert.AreEqual(("", "Hall A"), (changes[0].OldValue, changes[0].NewValue));
        Assert.AreEqual(("Hall A", "hall B"), (changes[1].OldValue, changes[1].NewValue));
        Assert.AreEqual((HallB.ToString(), ""), (changes[2].OldValue, changes[2].NewValue), "a location deleted in GroupManager falls back to the id");
        Assert.AreEqual("LocationId", WorkstationConstants.History.LOCATION);
    }

    [TestMethod]
    public void UT_LOC_08_Keeping_the_location_adds_no_history_entry()
    {
        var (env, _) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", HallA);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { LocationSent = true, LocationId = HallA }).Successful);

        Assert.AreEqual(1, env.Store.Records[created.Id].History.Count, "only the creation");
    }

    // ---- read: the name is looked up ----

    [TestMethod]
    public void UT_LOC_09_Summary_and_detail_show_the_current_name_and_an_orphan_id_has_none()
    {
        var (env, locations) = CreateEnv();
        var created = CreateWithLocation(env, "WS-1", Office);
        var other = CreateWithLocation(env, "WS-2", null);

        var snapshot = (JArray)env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s1"))["Workstations"]!;
        var summary = snapshot.Cast<JObject>().Single(item => item["Id"]!.Value<string>() == created.Id.ToString());
        Assert.AreEqual(Office.ToString(), summary[Fields.LOCATION_ID]!.Value<string>());
        Assert.AreEqual("Office", summary[Fields.LOCATION_NAME]!.Value<string>());
        var empty = snapshot.Cast<JObject>().Single(item => item["Id"]!.Value<string>() == other.Id.ToString());
        Assert.AreEqual(JTokenType.Null, empty[Fields.LOCATION_ID]!.Type);
        Assert.AreEqual(string.Empty, empty[Fields.LOCATION_NAME]!.Value<string>());

        // renamed in GroupManager: shown with the new name, nothing was stored
        locations.Locations[locations.Locations.FindIndex(location => location.Id == Office)] = new WorkstationLocation(Office, "Office 2");
        Assert.AreEqual("Office 2", DetailOf(env, created.Id)[Fields.LOCATION_NAME]!.Value<string>());

        // deleted in GroupManager: the id stays, the name is empty
        locations.Locations.RemoveAll(location => location.Id == Office);
        var orphan = DetailOf(env, created.Id);
        Assert.AreEqual(Office.ToString(), orphan[Fields.LOCATION_ID]!.Value<string>());
        Assert.AreEqual(string.Empty, orphan[Fields.LOCATION_NAME]!.Value<string>());

        // GroupManager down: same as unknown
        locations.Available = false;
        Assert.AreEqual(string.Empty, DetailOf(env, created.Id)[Fields.LOCATION_NAME]!.Value<string>());
    }

    [TestMethod]
    public void UT_LOC_09_A_snapshot_reads_GroupManager_once_and_not_at_all_without_locations()
    {
        var (env, locations) = CreateEnv();
        _ = CreateWithLocation(env, "WS-1", null);
        var reads = locations.Reads;

        _ = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s1"));
        Assert.AreEqual(reads, locations.Reads, "no workstation has a location");

        _ = CreateWithLocation(env, "WS-2", HallA);
        _ = CreateWithLocation(env, "WS-3", HallB);
        reads = locations.Reads;
        _ = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s2"));
        Assert.AreEqual(reads + 1, locations.Reads);
    }

    [TestMethod]
    public void UT_LOC_09_The_push_carries_the_location_name()
    {
        var (env, _) = CreateEnv();
        var websocket = Guid.NewGuid();
        _ = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s1"), websocket);

        _ = CreateWithLocation(env, "WS-1", HallA);

        var pushed = (JObject)env.Sender.Sent.Single(sent => sent.WebsocketId == websocket).Message[0]["Workstation"]!;
        Assert.AreEqual(HallA.ToString(), pushed[Fields.LOCATION_ID]!.Value<string>());
        Assert.AreEqual("Hall A", pushed[Fields.LOCATION_NAME]!.Value<string>());
    }

    // ---- GroupManagerLocationDirectory ----

    [TestMethod]
    public void UT_LOC_10_The_GroupManager_client_is_created_on_first_use_and_again_after_a_failure()
    {
        var created = 0;
        FakeGroupManagerSource? source = null;
        var now = 0L;
        var directory = new GroupManagerLocationDirectory(() =>
        {
            created++;
            return source;
        }, TimeSpan.FromSeconds(2), () => now);

        Assert.AreEqual(0, created, "lazy");
        Assert.IsFalse(directory.TryGetLocations(out var locations), "GroupManager not there");
        Assert.AreEqual(0, locations.Count);
        Assert.AreEqual(1, created);

        source = new FakeGroupManagerSource();
        source.Locations.Add(new WorkstationLocation(HallA, "Hall A"));
        source.Locations.Add(new WorkstationLocation(HallA, "Hall A again"));
        source.Locations.Add(new WorkstationLocation(Guid.Empty, "no id"));
        Assert.IsTrue(directory.TryGetLocations(out locations), "tried again");
        Assert.AreEqual(2, created);
        Assert.AreEqual(1, locations.Count, "duplicates and the empty id are dropped");
        Assert.AreEqual("Hall A", locations[0].Name);
    }

    [TestMethod]
    public void UT_LOC_10_A_read_is_kept_a_few_seconds_only()
    {
        var source = new FakeGroupManagerSource();
        source.Locations.Add(new WorkstationLocation(HallA, "Hall A"));
        var now = 0L;
        var directory = new GroupManagerLocationDirectory(() => source, TimeSpan.FromSeconds(2), () => now);

        Assert.IsTrue(directory.TryGetLocations(out _));
        source.Locations.Add(new WorkstationLocation(HallB, "Hall B"));
        now = 1_000;
        Assert.IsTrue(directory.TryGetLocations(out var cached));
        Assert.AreEqual(1, cached.Count, "within the cache time");
        Assert.AreEqual(1, source.Reads);

        now = 2_500;
        Assert.IsTrue(directory.TryGetLocations(out var fresh));
        Assert.AreEqual(2, fresh.Count, "the change in GroupManager is seen");
        Assert.AreEqual(2, source.Reads);
    }

    [TestMethod]
    public void UT_LOC_10_A_failing_or_throwing_read_is_no_exception_and_the_client_is_created_again()
    {
        var source = new FakeGroupManagerSource { Fail = true };
        var created = 0;
        var now = 0L;
        var directory = new GroupManagerLocationDirectory(() =>
        {
            created++;
            return source;
        }, TimeSpan.FromSeconds(2), () => now);

        Assert.IsFalse(directory.TryGetLocations(out _));
        source.Fail = false;
        source.Throw = true;
        Assert.IsFalse(directory.TryGetLocations(out _));
        source.Throw = false;
        Assert.IsTrue(directory.TryGetLocations(out _));
        Assert.AreEqual(3, created, "a failed read makes the next call create the client again");

        var throwingFactory = new GroupManagerLocationDirectory(() => throw new InvalidOperationException("no ilp"), TimeSpan.FromSeconds(2), () => now);
        Assert.IsFalse(throwingFactory.TryGetLocations(out var none));
        Assert.AreEqual(0, none.Count);
    }

    [TestMethod]
    public void UT_LOC_10_A_module_without_GroupManager_starts_and_answers_the_options()
    {
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(FSDEV.MOD.Emt.Emt.Constants.Ilp.Paths.ROOT));
        ilp.Put(new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.WORKSTATIONS));
        var env = new Env();
        var directory = new GroupManagerLocationDirectory(() => null, TimeSpan.FromSeconds(2), () => 0);

        var module = WorkstationModule.Build(ilp, new FakeFesClient(), env.Permissions, Env.ConfigJson(), 1000, new FSDEV.Common.Translations.Translations("none"), new FakeClock(), null, null, directory)!;

        Assert.IsNotNull(module.Service, "started");
        var options = module.Service!.GetOptions(Env.View1);
        Assert.IsTrue(options.Successful, options.Reason);
        Assert.IsFalse(options.Value!.LocationsAvailable);
    }
}
