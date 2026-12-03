using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.StateChanges.Changes;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationStoreTests
{
    private static WorkstationRecord CreateRecord(WorkstationPosition? position = null) => new()
    {
        Id = Guid.NewGuid(),
        Code = "WS-Pick-01",
        CodeKey = "WS-PICK-01",
        Name = "Picking station 1",
        Active = false,
        Position = position,
        Description = "d",
        ErrorCodeIds = [Guid.NewGuid(), Guid.NewGuid()],
        CurrentUserId = Env.View1,
        CreatedBy = Env.Mgr1,
        CreatedByName = "mgr1",
        CreatedAt = 1_763_900_000_000,
        ChangedBy = Env.Mgr2,
        ChangedByName = "mgr2",
        ChangedAt = 1_763_900_001_000,
        Version = 3,
        History =
        [
            WorkstationHistoryEntry.Event(1_763_900_000_000, Env.Mgr1, "mgr1", WorkstationConstants.History.EVENT_CREATED),
            WorkstationHistoryEntry.FieldChanges(1_763_900_001_000, Env.Mgr2, "mgr2", [new("Name", "", "Picking station 1"), new("Active", "True", "False")]),
        ],
        CreateRequestId = "c1",
        LastRequestId = "u3",
    };

    private static string PathOf(WorkstationRecord record) => $"Emt/Workstations/{record.Id}";

    private static void AssertSame(WorkstationRecord expected, WorkstationRecord actual)
    {
        foreach (var property in typeof(WorkstationRecord).GetProperties())
        {
            if (property.GetValue(expected) is List<WorkstationHistoryEntry> expectedHistory)
            {
                Assert.AreEqual(WorkstationHistoryJson.Serialize(expectedHistory), WorkstationHistoryJson.Serialize((List<WorkstationHistoryEntry>)property.GetValue(actual)!), property.Name);
                continue;
            }

            if (property.GetValue(expected) is List<Guid> expectedIds)
            {
                CollectionAssert.AreEqual(expectedIds, (List<Guid>)property.GetValue(actual)!, property.Name);
                continue;
            }

            Assert.AreEqual(property.GetValue(expected), property.GetValue(actual), property.Name);
        }
    }

    [TestMethod]
    public void UT_STORE_WS_01_A_workstation_survives_a_round_trip_through_the_ilp_schema()
    {
        foreach (var position in new[] { null, Env.Hall2Og })
        {
            var record = CreateRecord(position);

            var state = WorkstationIlpMapper.ToIlpState(record);

            Assert.AreEqual(PathOf(record), state.Key);
            Assert.AreEqual(position is not null, state.ContainsKey(new StringState("Position")), "no position = no key (07 §6)");
            Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
            AssertSame(record, parsed);
        }
    }

    [TestMethod]
    public void UT_STORE_WS_01_The_ilp_types_follow_the_contract()
    {
        var state = WorkstationIlpMapper.ToIlpState(CreateRecord(Env.Hall2Og));

        Assert.IsInstanceOfType<BoolState>(state[new StringState("Active")]);
        Assert.IsInstanceOfType<LongState>(state[new StringState("Version")]);
        Assert.IsInstanceOfType<LongState>(state[new StringState("CreatedAt")]);
        Assert.IsInstanceOfType<StringState>(state[new StringState("CodeKey")]);
        var position = (DictionaryState<StringState, IBaseState>)state[new StringState("Position")];
        Assert.IsInstanceOfType<DoubleState>(position[new StringState("X")]);
        Assert.IsInstanceOfType<DoubleState>(position[new StringState("Y")]);
        Assert.IsInstanceOfType<IntState>(position[new StringState("Z")]);
        Assert.IsInstanceOfType<StringState>(position[new StringState("Hall")]);
        Assert.IsInstanceOfType<IntState>(position[new StringState("Floor")]);
        Assert.IsInstanceOfType<StringState>(position[new StringState("FloorRange")]);
    }

    [TestMethod]
    public void UT_STORE_WS_01_Broken_states_are_not_parsed()
    {
        var state = WorkstationIlpMapper.ToIlpState(CreateRecord());
        state[new StringState("Active")] = new StringState("yes");
        Assert.IsFalse(WorkstationIlpMapper.TryParse(state, out _));

        state = WorkstationIlpMapper.ToIlpState(CreateRecord());
        state[new StringState("Position")] = new StringState("x");
        Assert.IsFalse(WorkstationIlpMapper.TryParse(state, out _));

        Assert.IsFalse(WorkstationIlpMapper.TryParse(new StringState("Emt/Workstations/x", "x"), out _));
    }

    [TestMethod]
    public void UT_STORE_WS_01_Keys_of_the_earlier_schema_are_ignored()
    {
        var record = CreateRecord();
        var state = WorkstationIlpMapper.ToIlpState(record);
        foreach (var key in new[] { "TypeId", "Status", "Notes" })
        {
            state[new StringState(key)] = new StringState("old");
        }

        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
        AssertSame(record, parsed);
    }

    /// <summary>
    /// An earlier schema had a Name too (then removed); it means the same as the Name of today, so a workstation written then shows it
    /// again. A record without the key has no name.
    /// </summary>
    [TestMethod]
    public void UT_STORE_WS_04_The_name_of_the_earlier_schema_is_read_and_a_missing_name_is_empty()
    {
        var state = WorkstationIlpMapper.ToIlpState(CreateRecord());
        state[new StringState("Name")] = new StringState("Packing old");
        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
        Assert.AreEqual("Packing old", parsed.Name);

        _ = state.Remove(new StringState("Name"), out _);
        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out parsed));
        Assert.AreEqual(string.Empty, parsed.Name);
    }

    [TestMethod]
    public void UT_STORE_WS_02_Create_sends_one_create_with_the_position_keyed_and_no_duplicate_keys()
    {
        var ilp = new FakeIlp();
        var record = CreateRecord(Env.Hall1Eg);

        Assert.IsTrue(new IlpWorkstationStore(ilp).TryCreate(record));

        var created = ilp.Sent.Single().Changes.OfType<CreateState>().Select(change => change.FutureState.Key).ToList();
        CollectionAssert.Contains(created, PathOf(record));
        CollectionAssert.Contains(created, $"{PathOf(record)}/Position");
        CollectionAssert.Contains(created, $"{PathOf(record)}/Position/Hall");
        CollectionAssert.Contains(created, $"{PathOf(record)}/Code");
        CollectionAssert.AllItemsAreUnique(created);
    }

    [TestMethod]
    public void UT_STORE_WS_02_A_rejected_change_request_is_a_failure()
    {
        var ilp = new FakeIlp { Response = ExecutionResponse.REJECTED_VALIDATION_FAILED };

        Assert.IsFalse(new IlpWorkstationStore(ilp).TryCreate(CreateRecord()));
    }

    [TestMethod]
    public void UT_STORE_WS_03_Update_changes_only_what_changed()
    {
        var ilp = new FakeIlp();
        var record = CreateRecord(Env.Hall1Eg);
        ilp.Put(WorkstationIlpMapper.ToIlpState(record));

        var changed = record.Clone();
        changed.Description = "Picking 1 – Nord";
        changed.Version = 4;
        changed.Position = Env.Hall1Eg with { X = 300 };

        Assert.IsTrue(new IlpWorkstationStore(ilp).TryUpdate(changed));

        var request = ilp.Sent.Single();
        Assert.IsFalse(request.Changes.OfType<CreateState>().Any(), "nothing is created");
        Assert.IsFalse(request.Changes.OfType<DeleteState>().Any(), "nothing is deleted");
        var changedKeys = request.Changes.OfType<ChangeState>().Select(change => change.FutureState.Key[(PathOf(record).Length + 1)..]).ToList();
        CollectionAssert.AreEquivalent(new[] { "Description", "Version", "Position/X" }, changedKeys);
    }

    [TestMethod]
    public void UT_STORE_WS_03_Placing_and_removing_the_position_creates_and_deletes_the_dictionary()
    {
        var ilp = new FakeIlp();
        var record = CreateRecord();
        ilp.Put(WorkstationIlpMapper.ToIlpState(record));
        var store = new IlpWorkstationStore(ilp);

        var placed = record.Clone();
        placed.Position = Env.Hall2Og;
        Assert.IsTrue(store.TryUpdate(placed));
        var created = ilp.Sent.Single().Changes.OfType<CreateState>().Select(change => change.FutureState.Key).ToList();
        CollectionAssert.Contains(created, $"{PathOf(record)}/Position");
        CollectionAssert.AllItemsAreUnique(created);

        ilp.Sent.Clear();
        ilp.Put(WorkstationIlpMapper.ToIlpState(placed));
        var removed = placed.Clone();
        removed.Position = null;
        Assert.IsTrue(store.TryUpdate(removed));
        var deleted = ilp.Sent.Single().Changes.OfType<DeleteState>().Select(change => change.FormerState.Key).ToList();
        CollectionAssert.Contains(deleted, $"{PathOf(record)}/Position");
        Assert.IsFalse(ilp.Sent.Single().Changes.OfType<CreateState>().Any());
    }

    [TestMethod]
    public void UT_STORE_WS_03_Update_of_a_workstation_that_is_not_on_ilp_fails()
    {
        var ilp = new FakeIlp();

        Assert.IsFalse(new IlpWorkstationStore(ilp).TryUpdate(CreateRecord()));
        Assert.AreEqual(0, ilp.Sent.Count);
    }

    [TestMethod]
    public void UT_STORE_WS_04_Delete_deletes_the_workstation_and_a_missing_one_is_fine()
    {
        var ilp = new FakeIlp();
        var record = CreateRecord(Env.Hall1Eg);
        ilp.Put(WorkstationIlpMapper.ToIlpState(record));
        var store = new IlpWorkstationStore(ilp);

        Assert.IsTrue(store.TryDelete(record.Id));
        var deleted = ilp.Sent.Single().Changes.OfType<DeleteState>().Select(change => change.FormerState.Key).ToList();
        CollectionAssert.Contains(deleted, PathOf(record));

        ilp.Sent.Clear();
        Assert.IsTrue(store.TryDelete(Guid.NewGuid()));
        Assert.AreEqual(0, ilp.Sent.Count);
    }

    [TestMethod]
    public void UT_STORE_WS_05_Roots_are_created_once_and_a_wrong_type_fails()
    {
        var ilp = new FakeIlp();
        var store = new IlpWorkstationStore(ilp);

        Assert.IsTrue(store.TryEnsureRoots());
        var created = ilp.Sent.Single().Changes.OfType<CreateState>().Select(change => change.FutureState.Key).ToList();
        CollectionAssert.AreEquivalent(new[] { Constants.Ilp.Paths.ROOT, "Emt/Workstations" }, created, "only the roots of the workstations (05 ADR-017)");

        ilp.Sent.Clear();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.ROOT));
        ilp.Put(new DictionaryState<StringState, IBaseState>("Emt/Workstations"));
        Assert.IsTrue(store.TryEnsureRoots());
        Assert.AreEqual(0, ilp.Sent.Count, "nothing to create");

        var broken = new FakeIlp();
        broken.Put(new StringState("Emt/Workstations", "x"));
        Assert.IsFalse(new IlpWorkstationStore(broken).TryEnsureRoots());
    }

    [TestMethod]
    public void UT_STORE_WS_06_Load_reads_all_workstations_and_skips_broken_ones()
    {
        var ilp = new FakeIlp();
        var first = CreateRecord(Env.Hall1Eg);
        var second = CreateRecord();
        var broken = WorkstationIlpMapper.ToIlpState(CreateRecord());
        broken[new StringState("Version")] = new StringState("x");
        var root = new DictionaryState<StringState, IBaseState>("Emt/Workstations")
        {
            [new StringState(first.Id.ToString())] = WorkstationIlpMapper.ToIlpState(first),
            [new StringState(second.Id.ToString())] = WorkstationIlpMapper.ToIlpState(second),
            [new StringState(Guid.NewGuid().ToString())] = broken,
        };
        ilp.Put(root);

        Assert.IsTrue(new IlpWorkstationStore(ilp).TryLoadAll(out var records));

        CollectionAssert.AreEquivalent(new[] { first.Id, second.Id }, records.Select(record => record.Id).ToArray());
        Assert.AreEqual(Env.Hall1Eg, records.Single(record => record.Id == first.Id).Position);
    }
}
