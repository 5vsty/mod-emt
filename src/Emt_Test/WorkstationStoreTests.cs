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

    // ---- FEATURE-2026-007: type, template, edit version (UT-STO-01…03 of 08) ----

    private static readonly Guid CodeA = Guid.Parse("e0000000-0000-0000-0000-00000000000a");
    private static readonly Guid CodeB = Guid.Parse("e0000000-0000-0000-0000-00000000000b");
    private static readonly Guid CodeC = Guid.Parse("e0000000-0000-0000-0000-00000000000c");

    private static WorkstationTemplateRecord CreateTemplate() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Đóng gói",
        NameKey = WorkstationTemplateRecord.ToNameKey("Đóng gói"),
        ErrorCodeIds = [CodeB, CodeA],
        CreatedBy = Env.Mgr1,
        CreatedByName = "mgr1",
        CreatedAt = 1_763_900_000_000,
        ChangedBy = Env.Mgr2,
        ChangedByName = "mgr2",
        ChangedAt = 1_763_900_002_000,
        Version = 2,
        CreateRequestId = "t1",
    };

    /// <summary>A workstation of the given type using the template (or none), changed by a template once: Version 4, EditVersion 3.</summary>
    private static WorkstationRecord CreateLinkedRecord(string type, Guid? templateId) => new()
    {
        Id = Guid.NewGuid(),
        Code = "WS-Pack-03",
        CodeKey = "WS-PACK-03",
        Name = "Pack 3",
        Active = true,
        Description = "d",
        ErrorCodeIds = templateId is null ? [] : [CodeB, CodeA],
        Type = type,
        TemplateId = templateId,
        CreatedBy = Env.Mgr1,
        CreatedByName = "mgr1",
        CreatedAt = 1_763_900_000_000,
        ChangedBy = Env.Mgr2,
        ChangedByName = "mgr2",
        ChangedAt = 1_763_900_001_000,
        Version = 4,
        EditVersion = 3,
        CreateRequestId = "c3",
        LastRequestId = "u3",
    };

    private static void AssertSameTemplate(WorkstationTemplateRecord expected, WorkstationTemplateRecord actual)
    {
        foreach (var property in typeof(WorkstationTemplateRecord).GetProperties())
        {
            if (property.GetValue(expected) is List<Guid> expectedIds)
            {
                CollectionAssert.AreEqual(expectedIds, (List<Guid>)property.GetValue(actual)!, property.Name);
                continue;
            }

            Assert.AreEqual(property.GetValue(expected), property.GetValue(actual), property.Name);
        }
    }

    [TestMethod]
    public void UT_STO_01_A_record_written_before_the_type_is_EMT_without_template_and_edited_at_its_version()
    {
        var state = WorkstationIlpMapper.ToIlpState(CreateRecord());
        foreach (var key in new[] { "Type", "TemplateId", "EditVersion" })
        {
            Assert.IsTrue(state.Remove(new StringState(key), out _), key);
        }

        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
        Assert.AreEqual(WorkstationConstants.Types.EMT, parsed.Type);
        Assert.IsNull(parsed.TemplateId);
        Assert.AreEqual(3L, parsed.Version);
        Assert.AreEqual(3L, parsed.EditVersion, "missing = Version (07 §5)");
        Assert.AreEqual(3L, parsed.GetEditVersion());

        // the key TypeId of the earlier schema is not the type; an empty type is EMT as well
        state[new StringState("TypeId")] = new StringState("Picking");
        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out parsed));
        Assert.AreEqual(WorkstationConstants.Types.EMT, parsed.Type);
        state[new StringState("Type")] = new StringState(string.Empty);
        state[new StringState("TemplateId")] = new StringState("not an id");
        Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out parsed), "a broken template id does not lose the workstation");
        Assert.AreEqual(WorkstationConstants.Types.EMT, parsed.Type);
        Assert.IsNull(parsed.TemplateId);
    }

    [TestMethod]
    public void UT_STO_02_Type_template_and_edit_version_survive_a_round_trip_and_so_does_a_template()
    {
        foreach (var record in new[] { CreateLinkedRecord(WorkstationConstants.Types.EMT, Guid.NewGuid()), CreateLinkedRecord(WorkstationConstants.Types.INSTRUCTIONS, null) })
        {
            var state = WorkstationIlpMapper.ToIlpState(record);

            Assert.IsInstanceOfType<StringState>(state[new StringState("Type")]);
            Assert.IsInstanceOfType<StringState>(state[new StringState("TemplateId")]);
            Assert.IsInstanceOfType<LongState>(state[new StringState("EditVersion")]);
            Assert.AreEqual(record.TemplateId?.ToString() ?? string.Empty, ((StringState)state[new StringState("TemplateId")]).Value, "\"\" = no template");
            Assert.IsTrue(WorkstationIlpMapper.TryParse(state, out var parsed));
            AssertSame(record, parsed);
        }

        var template = CreateTemplate();
        var templateState = WorkstationTemplateIlpMapper.ToIlpState(template);
        Assert.AreEqual($"Emt/WorkstationTemplates/{template.Id}", templateState.Key);
        Assert.AreEqual($"{CodeB},{CodeA}", ((StringState)templateState[new StringState("ErrorCodeIds")]).Value, "the order of the template is kept");
        Assert.IsInstanceOfType<LongState>(templateState[new StringState("Version")]);
        Assert.IsTrue(WorkstationTemplateIlpMapper.TryParse(templateState, out var parsedTemplate));
        AssertSameTemplate(template, parsedTemplate);

        // a broken template is skipped when the templates are loaded, the others are read
        var broken = WorkstationTemplateIlpMapper.ToIlpState(CreateTemplate());
        broken[new StringState("Version")] = new StringState("x");
        Assert.IsFalse(WorkstationTemplateIlpMapper.TryParse(broken, out _));
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>("Emt/WorkstationTemplates")
        {
            [new StringState(template.Id.ToString())] = WorkstationTemplateIlpMapper.ToIlpState(template),
            [new StringState(Guid.NewGuid().ToString())] = broken,
        });
        Assert.IsTrue(new IlpWorkstationStore(ilp).TryLoadTemplates(out var loaded));
        Assert.AreEqual(template.Id, loaded.Single().Id);
        Assert.IsTrue(new IlpWorkstationStore(new FakeIlp()).TryLoadTemplates(out var none), "no root yet: no template");
        Assert.AreEqual(0, none.Count);
    }

    /// <summary>
    /// S-1 of 09: changing the codes of a template or deleting it writes the template and every workstation using it in ONE change request
    /// (05 ADR-03, NFR-06); the ILP server applies all of it or nothing, a rejected request is a failure and nothing is sent again in parts.
    /// </summary>
    [TestMethod]
    public void UT_STO_03_A_template_and_its_workstations_are_written_in_one_change_request_and_a_rejection_writes_nothing()
    {
        var ilp = new FakeIlp();
        var template = CreateTemplate();
        ilp.Put(WorkstationTemplateIlpMapper.ToIlpState(template));
        var linked = Enumerable.Range(0, 3).Select(_ => CreateLinkedRecord(WorkstationConstants.Types.EMT, template.Id)).ToList();
        foreach (var workstation in linked)
        {
            ilp.Put(WorkstationIlpMapper.ToIlpState(workstation));
        }

        var store = new IlpWorkstationStore(ilp);
        var changedTemplate = template.Clone();
        changedTemplate.ErrorCodeIds = [CodeA, CodeC];
        changedTemplate.Version = 3;
        var changed = linked.Select(workstation =>
        {
            var copy = workstation.Clone();
            copy.ErrorCodeIds = [CodeA, CodeC];
            copy.Version = 5;
            return copy;
        }).ToList();

        Assert.IsTrue(store.TryApplyTemplateChange(changedTemplate, false, changed));

        var request = ilp.Sent.Single();
        var changedKeys = request.Changes.OfType<ChangeState>().Select(change => change.FutureState.Key).ToList();
        CollectionAssert.Contains(changedKeys, $"Emt/WorkstationTemplates/{template.Id}/ErrorCodeIds");
        CollectionAssert.Contains(changedKeys, $"Emt/WorkstationTemplates/{template.Id}/Version");
        foreach (var workstation in linked)
        {
            CollectionAssert.Contains(changedKeys, $"{PathOf(workstation)}/ErrorCodeIds");
            CollectionAssert.Contains(changedKeys, $"{PathOf(workstation)}/Version");
            Assert.IsFalse(changedKeys.Contains($"{PathOf(workstation)}/EditVersion"), "the edit version is kept");
        }

        Assert.IsFalse(request.Changes.OfType<CreateState>().Any() || request.Changes.OfType<DeleteState>().Any());

        // deleting: the template goes and the workstations lose it, in the same request
        ilp.Sent.Clear();
        var detached = linked.Select(workstation =>
        {
            var copy = workstation.Clone();
            copy.TemplateId = null;
            copy.Version = 5;
            return copy;
        }).ToList();
        Assert.IsTrue(store.TryApplyTemplateChange(template, true, detached));
        request = ilp.Sent.Single();
        var deletedKeys = request.Changes.OfType<DeleteState>().Select(change => change.FormerState.Key).ToList();
        CollectionAssert.Contains(deletedKeys, $"Emt/WorkstationTemplates/{template.Id}");
        Assert.IsTrue(deletedKeys.All(key => key.StartsWith($"Emt/WorkstationTemplates/{template.Id}", StringComparison.Ordinal)), "only the template is deleted");
        CollectionAssert.AreEquivalent(
            linked.SelectMany(workstation => new[] { $"{PathOf(workstation)}/TemplateId", $"{PathOf(workstation)}/Version" }).ToArray(),
            request.Changes.OfType<ChangeState>().Select(change => change.FutureState.Key).ToArray());

        // rejected by ILP: a failure, and nothing is sent again (no part of it is written on its own)
        ilp.Sent.Clear();
        ilp.Response = ExecutionResponse.REJECTED_VALIDATION_FAILED;
        Assert.IsFalse(store.TryApplyTemplateChange(changedTemplate, false, changed));
        Assert.IsFalse(store.TryApplyTemplateChange(template, true, detached));
        Assert.AreEqual(2, ilp.Sent.Count, "one request per attempt");
        Assert.IsTrue(ilp.TryGetState($"Emt/WorkstationTemplates/{template.Id}", out var stored));
        Assert.IsTrue(WorkstationTemplateIlpMapper.TryParse(stored, out var unchanged));
        CollectionAssert.AreEqual(template.ErrorCodeIds, unchanged.ErrorCodeIds);

        // a workstation that is not on ILP: nothing is sent at all
        ilp.Sent.Clear();
        ilp.Response = ExecutionResponse.SUCCEEDED;
        Assert.IsFalse(store.TryApplyTemplateChange(changedTemplate, false, [.. changed, CreateLinkedRecord(WorkstationConstants.Types.EMT, template.Id)]));
        Assert.AreEqual(0, ilp.Sent.Count);

        // the root of the templates is created once, a state of another type fails
        var fresh = new FakeIlp();
        Assert.IsTrue(new IlpWorkstationStore(fresh).TryEnsureTemplateRoot());
        CollectionAssert.AreEqual(new[] { "Emt/WorkstationTemplates" }, fresh.Sent.Single().Changes.OfType<CreateState>().Select(change => change.FutureState.Key).ToArray());
        fresh.Sent.Clear();
        fresh.Put(new DictionaryState<StringState, IBaseState>("Emt/WorkstationTemplates"));
        Assert.IsTrue(new IlpWorkstationStore(fresh).TryEnsureTemplateRoot());
        Assert.AreEqual(0, fresh.Sent.Count);
        var broken = new FakeIlp();
        broken.Put(new StringState("Emt/WorkstationTemplates", "x"));
        Assert.IsFalse(new IlpWorkstationStore(broken).TryEnsureTemplateRoot());
    }
}
