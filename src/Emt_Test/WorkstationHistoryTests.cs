using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using H = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.History;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>The history of a workstation (window section "History", like DeviceManager) and the Name column of the table.</summary>
[TestClass]
public class WorkstationHistoryTests
{
    private static readonly Guid CodeA = Guid.Parse("e0000000-0000-0000-0000-00000000000a");

    private static JArray HistoryOf(Env env, Guid workstationId) =>
        (JArray)env.SendSingle(Env.View1, Env.Request(Requests.GET, workstationId.ToString()))["Workstation"]![WorkstationConstants.Fields.HISTORY]!;

    private static Dictionary<string, (string Old, string New)> ChangesOf(JToken entry) =>
        ((JArray)entry["Changes"]!).ToDictionary(change => change["FieldName"]!.Value<string>()!, change => (change["OldValue"]!.Value<string>()!, change["NewValue"]!.Value<string>()!));

    [TestMethod]
    public void UT_HIS_01_Creating_adds_the_created_event_with_the_user()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");

        var history = HistoryOf(env, workstation.Id);

        Assert.AreEqual(1, history.Count);
        Assert.AreEqual((int)WorkstationHistoryType.Event, history[0]["Type"]!.Value<int>());
        Assert.AreEqual(H.EVENT_CREATED, history[0]["EventName"]!.Value<string>());
        Assert.AreEqual("mgr1", history[0]["UserName"]!.Value<string>());
        Assert.AreEqual(workstation.CreatedAt, history[0]["PerformedDate"]!.Value<long>());
    }

    [TestMethod]
    public void UT_HIS_02_A_save_records_every_changed_field_with_old_and_new_value_newest_first()
    {
        var env = new Env();
        env.CatalogStorage.Codes[CodeA] = new ErrorCode { Id = CodeA, Code = "E-001", Title = "Printer jam", Active = true };
        env.Build();
        var workstation = env.Create("WS-PICK-01", description: "old");
        env.Clock.UtcNowMs += 60_000;

        var result = env.Service.Update(Env.Mgr2, "u1", workstation.Id, 1, new WorkstationInput
        {
            Name = "Picking 1",
            Active = false,
            Description = "new",
            Position = Env.Hall2Og,
            PositionSent = true,
            ErrorCodeIds = [CodeA],
            CurrentUserSent = true,
            CurrentUserId = Env.View1,
        });
        Assert.IsTrue(result.Successful, result.Reason);

        var history = HistoryOf(env, workstation.Id);
        Assert.AreEqual(2, history.Count);
        Assert.AreEqual((int)WorkstationHistoryType.Changes, history[0]["Type"]!.Value<int>(), "newest first");
        Assert.AreEqual("mgr2", history[0]["UserName"]!.Value<string>());
        var changes = ChangesOf(history[0]);
        Assert.AreEqual(("", "Picking 1"), changes[H.NAME]);
        Assert.AreEqual(("True", "False"), changes[H.ACTIVE]);
        Assert.AreEqual(("old", "new"), changes[H.DESCRIPTION]);
        Assert.AreEqual(("", "Hall 2 / OG (X 1520.5, Y -830)"), changes[H.POSITION]);
        Assert.AreEqual(("", "E-001"), changes[H.ERROR_CODES]);
        Assert.AreEqual(("", "view1"), changes[H.CURRENT_USER]);
        Assert.AreEqual(H.EVENT_CREATED, history[1]["EventName"]!.Value<string>());
    }

    [TestMethod]
    public void UT_HIS_03_A_save_without_a_visible_change_adds_no_entry_and_a_move_in_the_same_hall_is_one()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01", position: Env.Hall2Og);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { Description = workstation.Description }).Successful);
        Assert.AreEqual(1, HistoryOf(env, workstation.Id).Count, "same values: no entry");

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u2", workstation.Id, 2, new WorkstationInput { Position = Env.Hall2Og with { X = 1600 }, PositionSent = true }).Successful);
        var changes = ChangesOf(HistoryOf(env, workstation.Id)[0]);
        Assert.AreEqual(("Hall 2 / OG (X 1520.5, Y -830)", "Hall 2 / OG (X 1600, Y -830)"), changes[H.POSITION]);
    }

    [TestMethod]
    public void UT_HIS_04_A_workstation_from_before_the_history_shows_its_creation_and_last_change_and_keeps_them()
    {
        var env = new Env();
        var created = env.Create("WS-PICK-01");
        Assert.IsTrue(env.Service.Update(Env.Mgr2, "u1", created.Id, 1, new WorkstationInput { Description = "x" }).Successful);
        var stored = env.Store.Records[created.Id];
        stored.History = [];
        env.Build();

        var legacy = HistoryOf(env, created.Id);
        CollectionAssert.AreEqual(new[] { H.EVENT_CHANGED, H.EVENT_CREATED }, legacy.Select(entry => entry["EventName"]!.Value<string>()).ToArray());
        Assert.AreEqual("mgr2", legacy[0]["UserName"]!.Value<string>());

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u2", created.Id, 2, new WorkstationInput { Name = "N" }).Successful);
        var after = HistoryOf(env, created.Id);
        Assert.AreEqual(3, after.Count, "the shown entries are kept before the first real one");
        Assert.AreEqual((int)WorkstationHistoryType.Changes, after[0]["Type"]!.Value<int>());
        Assert.AreEqual(H.EVENT_CREATED, after[2]["EventName"]!.Value<string>());
    }

    [TestMethod]
    public void UT_HIS_05_The_history_keeps_the_newest_entries_and_survives_the_ilp_schema()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        for (var i = 1; i <= H.MAX_ENTRIES + 5; i++)
        {
            env.Clock.UtcNowMs += 1000;
            Assert.IsTrue(env.Service.Update(Env.Mgr1, $"u{i}", workstation.Id, i, new WorkstationInput { Description = $"d{i}" }).Successful);
        }

        var record = env.Store.Records[workstation.Id];
        Assert.AreEqual(H.MAX_ENTRIES, record.History.Count);
        Assert.AreEqual($"d{H.MAX_ENTRIES + 5}", record.History[^1].Changes.Single().NewValue);

        Assert.IsTrue(WorkstationIlpMapper.TryParse(WorkstationIlpMapper.ToIlpState(record), out var parsed));
        Assert.AreEqual(WorkstationHistoryJson.Serialize(record.History), WorkstationHistoryJson.Serialize(parsed.History));
    }

    [TestMethod]
    public void UT_HIS_06_A_broken_stored_history_is_empty_and_a_broken_entry_is_skipped()
    {
        Assert.AreEqual(0, WorkstationHistoryJson.Parse("not json").Count);
        Assert.AreEqual(0, WorkstationHistoryJson.Parse(null).Count);

        var good = WorkstationHistoryJson.ToJson(WorkstationHistoryEntry.Event(1, Env.Mgr1, "mgr1", H.EVENT_CREATED));
        var text = new JArray(good, new JObject { ["PerformedDate"] = "x" }).ToString();
        Assert.AreEqual(1, WorkstationHistoryJson.Parse(text).Count);
    }

    [TestMethod]
    public void UT_HIS_07_An_unknown_user_is_never_shown_with_its_id()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { CurrentUserSent = true, CurrentUserId = Env.Ed1 }).Successful);
        env.Source.Users.RemoveAll(user => user.UserId == Env.Ed1);

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u2", workstation.Id, 2, new WorkstationInput { CurrentUserSent = true, CurrentUserId = null }).Successful);

        Assert.AreEqual((H.UNKNOWN_USER, ""), ChangesOf(HistoryOf(env, workstation.Id)[0])[H.CURRENT_USER]);
    }

    [TestMethod]
    public void UT_TBL_05_The_name_is_a_column_of_the_table()
    {
        var env = new Env();
        var workstation = env.Create("WS-PICK-01");
        var renamed = env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { Name = "Picking 1" }).Value!;

        Assert.AreEqual("Picking 1", WorkstationListTable.ToRow(renamed, env.Config)[WorkstationListTable.NAME]);
        Assert.AreEqual(string.Empty, WorkstationListTable.ToRow(workstation, env.Config)[WorkstationListTable.NAME]);
    }
}
