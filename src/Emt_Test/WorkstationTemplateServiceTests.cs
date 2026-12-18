using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using H = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.History;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// FEATURE-2026-007: templates of error codes and the workstations using them (05 ADR-02, ADR-03; 07 §2.2, §3, §6). UT-LNK-01…08,
/// UT-TPL-01…06, UT-PRP-01 and 03…08 of 08 (UT-PRP-02 is in <see cref="WorkstationReportFilterTests"/>). Mgr1 plays U1, Mgr2 plays U4.
/// Catalog: A…E active, K and K2 deactivated after they were put on a template.
/// </summary>
[TestClass]
public class WorkstationTemplateServiceTests
{
    internal static readonly Guid A = Guid.Parse("e0000000-0000-0000-0000-00000000000a");
    internal static readonly Guid B = Guid.Parse("e0000000-0000-0000-0000-00000000000b");
    internal static readonly Guid C = Guid.Parse("e0000000-0000-0000-0000-00000000000c");
    internal static readonly Guid D = Guid.Parse("e0000000-0000-0000-0000-00000000000d");
    internal static readonly Guid E = Guid.Parse("e0000000-0000-0000-0000-00000000000e");
    internal static readonly Guid K = Guid.Parse("e0000000-0000-0000-0000-0000000000f1");
    internal static readonly Guid K2 = Guid.Parse("e0000000-0000-0000-0000-0000000000f2");

    private const string PACKING = "Đóng gói";

    internal static Env CreateEnv()
    {
        var env = new Env();
        foreach (var (id, code) in new[] { (A, "E-A"), (B, "E-B"), (C, "E-C"), (D, "E-D"), (E, "E-E"), (K, "E-K"), (K2, "E-K2") })
        {
            env.CatalogStorage.Codes[id] = new ErrorCode { Id = id, Code = code, Title = code, Active = true };
        }

        env.Build();
        return env;
    }

    /// <summary>K and K2 deactivated in the catalog (after they were put on templates); the services are started again.</summary>
    private static void DeactivateK(Env env)
    {
        env.CatalogStorage.Codes[K].Active = false;
        env.CatalogStorage.Codes[K2].Active = false;
        env.Build();
    }

    internal static WorkstationTemplateRecord CreateTemplate(Env env, string name, params Guid[] codes)
    {
        var result = env.Service.CreateTemplate(Env.Mgr1, Guid.NewGuid().ToString(), name, codes);
        Assert.IsTrue(result.Successful, $"{result.Reason} {string.Join(", ", result.ValidationErrors)}");
        return result.Value!.Template;
    }

    internal static WorkstationRecord CreateLinked(Env env, string code, Guid templateId, Guid? user = null)
    {
        var result = env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(), new WorkstationInput { Code = code, TemplateSent = true, TemplateId = templateId, CurrentUserSent = user is not null, CurrentUserId = user });
        Assert.IsTrue(result.Successful, $"{result.Reason} {string.Join(", ", result.ValidationErrors)}");
        return result.Value!.Workstation;
    }

    private static WorkstationRecord CreateManual(Env env, string code, params Guid[] codes)
    {
        var result = env.Service.Create(Env.Mgr1, Guid.NewGuid().ToString(), new WorkstationInput { Code = code, ErrorCodeIds = [.. codes] });
        Assert.IsTrue(result.Successful, $"{result.Reason} {string.Join(", ", result.ValidationErrors)}");
        return result.Value!.Workstation;
    }

    private static WorkstationRecord Get(Env env, Guid id) => env.Service.Get(Env.View1, id).Value!;

    private static WorkstationTemplateRecord GetTemplate(Env env, Guid id)
    {
        Assert.IsTrue(env.Templates.TryGet(id, out var template), "the template exists");
        return template;
    }

    private static Dictionary<string, (string Old, string New)> ChangesOf(WorkstationHistoryEntry entry) =>
        entry.Changes.ToDictionary(change => change.FieldName, change => (change.OldValue, change.NewValue));

    private static void AssertRejected<T>(WorkstationOperationResult<T> result, string field, string key)
    {
        Assert.AreEqual(Reasons.VALIDATION_FAILED, result.Reason);
        Assert.IsTrue(result.ValidationErrors.Any(error => error.Field == field && error.MessageKey == key), $"expected {field}/{key}, got {string.Join(", ", result.ValidationErrors)}");
    }

    // ---- UT-LNK: a workstation using a template ----

    [TestMethod]
    public void UT_LNK_01_A_workstation_created_with_a_template_gets_the_codes_and_the_name_of_the_template()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, B, A);

        var response = env.SendSingle(Env.Mgr1, Env.Request(Requests.CREATE, "c1", (Fields.CODE, "WS-0001"), (Fields.TYPE, "EMT"), (Fields.TEMPLATE_ID, template.Id.ToString()), (Fields.NAME, "Pack 3")));

        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        var detail = (JObject)response["Workstation"]!;
        Assert.AreEqual(template.Id.ToString(), detail[Fields.TEMPLATE_ID]!.Value<string>());
        Assert.AreEqual(PACKING, detail[Fields.TEMPLATE_NAME]!.Value<string>());
        CollectionAssert.AreEqual(new[] { B.ToString(), A.ToString() }, detail[Fields.ERROR_CODE_IDS]!.Values<string>().ToArray(), "the codes of the template in its order");
        var stored = env.Store.Records[Guid.Parse(detail["Id"]!.Value<string>()!)];
        Assert.AreEqual(template.Id, stored.TemplateId);
        CollectionAssert.AreEqual(new[] { B, A }, stored.ErrorCodeIds);
        Assert.AreEqual(1L, stored.EditVersion);
    }

    [TestMethod]
    public void UT_LNK_02_Codes_sent_next_to_a_template_have_to_be_the_codes_of_the_template()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);

        AssertRejected(env.Service.Create(Env.Mgr1, "c1", new WorkstationInput { Code = "WS-0001", TemplateSent = true, TemplateId = template.Id, ErrorCodeIds = [A, C] }), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_FROM_TEMPLATE);
        Assert.AreEqual(0, env.Index.Count);

        var created = env.Service.Create(Env.Mgr1, "c2", new WorkstationInput { Code = "WS-0001", TemplateSent = true, TemplateId = template.Id, ErrorCodeIds = [B, A] });
        Assert.IsTrue(created.Successful, "the same codes in another order are fine");
        CollectionAssert.AreEqual(new[] { A, B }, created.Value!.Workstation.ErrorCodeIds, "stored in the order of the template");

        var workstation = created.Value.Workstation;
        AssertRejected(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = template.Id, ErrorCodeIds = [A] }), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_FROM_TEMPLATE);
        var updated = env.Service.Update(Env.Mgr1, "u2", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = template.Id, ErrorCodeIds = [B, A], Description = "x" });
        Assert.IsTrue(updated.Successful, updated.Reason);
        Assert.AreEqual(template.Id, updated.Value!.TemplateId);
    }

    [TestMethod]
    public void UT_LNK_03_Choosing_a_template_takes_its_codes_and_writes_one_history_entry()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var workstation = CreateManual(env, "WS-0001", D);
        env.Clock.UtcNowMs += 60_000;

        var result = env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = template.Id });

        Assert.IsTrue(result.Successful, result.Reason);
        var stored = Get(env, workstation.Id);
        CollectionAssert.AreEqual(new[] { A, B }, stored.ErrorCodeIds);
        Assert.AreEqual(template.Id, stored.TemplateId);
        Assert.AreEqual(workstation.History.Count + 1, stored.History.Count, "one entry");
        var changes = ChangesOf(stored.History[^1]);
        CollectionAssert.AreEquivalent(new[] { H.TEMPLATE, H.ERROR_CODES }, changes.Keys.ToArray());
        Assert.AreEqual((string.Empty, PACKING), changes[H.TEMPLATE]);
        Assert.AreEqual(("E-D", "E-A, E-B"), changes[H.ERROR_CODES]);
        Assert.AreEqual(1, env.Index.CountLinkedTo(template.Id));
    }

    [TestMethod]
    public void UT_LNK_04_Removing_the_template_keeps_the_codes_shown_by_hand_and_leaves_the_template_alone()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B, C);
        var workstation = CreateLinked(env, "WS-0001", template.Id);

        var result = env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = null, ErrorCodeIds = [A, B, D] });

        Assert.IsTrue(result.Successful, result.Reason);
        var stored = Get(env, workstation.Id);
        Assert.IsNull(stored.TemplateId);
        CollectionAssert.AreEqual(new[] { A, B, D }, stored.ErrorCodeIds);
        CollectionAssert.AreEqual(new[] { A, B, C }, GetTemplate(env, template.Id).ErrorCodeIds, "the template keeps its codes");
        var changes = ChangesOf(stored.History[^1]);
        Assert.AreEqual((PACKING, string.Empty), changes[H.TEMPLATE]);
        Assert.AreEqual(("E-A, E-B, E-C", "E-A, E-B, E-D"), changes[H.ERROR_CODES]);
        Assert.IsFalse(changes.ContainsKey(H.TEMPLATE_SOURCE), "only for a change of the template itself");
    }

    [TestMethod]
    public void UT_LNK_05_The_error_code_window_cannot_take_a_code_away_from_a_workstation_using_a_template()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var workstation = CreateLinked(env, "WS-0001", template.Id);
        var writes = env.Store.Writes;

        // what the section "Workstation" of the error code window sends (FEATURE-2026-004): every field but TemplateId
        var response = env.SendSingle(Env.Ed1, Env.Request(Requests.UPDATE, "u1", (Fields.WORKSTATION_ID, workstation.Id.ToString()), (Fields.EXPECTED_VERSION, 1),
            (Fields.NAME, workstation.Name), (Fields.ACTIVE, true), (Fields.DESCRIPTION, workstation.Description), (Fields.ERROR_CODE_IDS, new JArray(B.ToString()))));

        Assert.AreEqual(Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>(), response.ToString());
        Assert.AreEqual(Fields.ERROR_CODE_IDS, response["ValidationErrors"]![0]!["Field"]!.Value<string>());
        Assert.AreEqual(Keys.ERROR_CODES_FROM_TEMPLATE, response["ValidationErrors"]![0]!["MessageKey"]!.Value<string>());
        var stored = Get(env, workstation.Id);
        CollectionAssert.AreEqual(new[] { A, B }, stored.ErrorCodeIds);
        Assert.AreEqual(template.Id, stored.TemplateId);
        Assert.AreEqual(1L, stored.Version);
        Assert.AreEqual(writes, env.Store.Writes, "nothing written");
    }

    [TestMethod]
    public void UT_LNK_06_A_deleted_template_cannot_be_chosen_or_kept_and_the_open_window_saves_by_hand()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var other = CreateTemplate(env, "Kho", C);
        var workstation = CreateLinked(env, "WS-0001", template.Id);
        var manual = CreateManual(env, "WS-0002", D);

        // U1 has the window of WS-0001 open (version 1); U4 deletes the template meanwhile
        Assert.IsTrue(env.Service.DeleteTemplate(Env.Mgr2, template.Id).Successful);
        Assert.IsTrue(env.Service.DeleteTemplate(Env.Mgr2, other.Id).Successful);

        AssertRejected(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = template.Id, Name = "N" }), Fields.TEMPLATE_ID, Keys.TEMPLATE_NOT_FOUND);
        AssertRejected(env.Service.Update(Env.Mgr1, "u2", manual.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = other.Id }), Fields.TEMPLATE_ID, Keys.TEMPLATE_NOT_FOUND);
        AssertRejected(env.Service.Create(Env.Mgr1, "c1", new WorkstationInput { Code = "WS-0003", TemplateSent = true, TemplateId = template.Id }), Fields.TEMPLATE_ID, Keys.TEMPLATE_NOT_FOUND);

        // the window goes back to "by hand" with the codes it shows and saves with the version it had
        var byHand = env.Service.Update(Env.Mgr1, "u3", workstation.Id, 1, new WorkstationInput { TemplateSent = true, TemplateId = null, ErrorCodeIds = [A, B], Name = "N" });
        Assert.IsTrue(byHand.Successful, byHand.Reason);
        Assert.IsNull(byHand.Value!.TemplateId);
        CollectionAssert.AreEqual(new[] { A, B }, byHand.Value.ErrorCodeIds);
        Assert.AreEqual("N", byHand.Value.Name);
        Assert.AreEqual(2, env.Index.Count);
    }

    [TestMethod]
    public void UT_LNK_07_A_workstation_by_hand_keeps_the_rules_of_before()
    {
        var env = CreateEnv();
        var more = Enumerable.Range(1, 4).Select(number =>
        {
            var id = Guid.NewGuid();
            env.CatalogStorage.Codes[id] = new ErrorCode { Id = id, Code = $"E-F{number}", Title = "F", Active = true };
            return id;
        }).ToArray();
        env.Build();
        var workstation = CreateManual(env, "WS-0001", A, B);
        DeactivateK(env);

        // the window of FEATURE-2026-007 always sends TemplateId: null for a workstation by hand
        WorkstationInput ByHand(params Guid[] codes) => new() { TemplateSent = true, TemplateId = null, ErrorCodeIds = [.. codes] };
        AssertRejected(env.Service.Update(Env.Mgr1, "u1", workstation.Id, 1, ByHand(A, B, K)), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        AssertRejected(env.Service.Update(Env.Mgr1, "u2", workstation.Id, 1, ByHand(A, B, Guid.NewGuid())), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        AssertRejected(env.Service.Update(Env.Mgr1, "u3", workstation.Id, 1, ByHand([A, B, C, D, E, .. more])), Fields.ERROR_CODE_IDS, Keys.ERROR_CODES_TOO_MANY);

        var eight = env.Service.Update(Env.Mgr1, "u4", workstation.Id, 1, ByHand([A, B, C, D, .. more]));
        Assert.IsTrue(eight.Successful, eight.Reason);
        Assert.AreEqual(8, eight.Value!.ErrorCodeIds.Count);
        Assert.IsNull(eight.Value.TemplateId);
    }

    [TestMethod]
    public void UT_LNK_08_A_template_with_a_deactivated_code_can_be_chosen_and_the_workstation_gets_that_code()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, K);
        var workstation = CreateManual(env, "WS-0001", B);
        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u0", workstation.Id, 1, new WorkstationInput { CurrentUserSent = true, CurrentUserId = Env.View1 }).Successful);
        DeactivateK(env);

        var result = env.Service.Update(Env.Mgr1, "u1", workstation.Id, 2, new WorkstationInput { TemplateSent = true, TemplateId = template.Id });

        Assert.IsTrue(result.Successful, $"{result.Reason} {string.Join(", ", result.ValidationErrors)} (BR-17)");
        CollectionAssert.AreEqual(new[] { A, K }, result.Value!.ErrorCodeIds);
        var assigned = env.Index.GetAssignment(Env.View1, out var at);
        Assert.AreEqual(workstation.Id, at!.Id);
        CollectionAssert.AreEquivalent(new[] { A, K }, assigned!.ToArray(), "the report page drops the deactivated code itself (FEATURE-2026-003)");
    }

    // ---- UT-TPL: the templates ----

    [TestMethod]
    public void UT_TPL_01_A_new_template_is_listed_at_once_sorted_by_name_with_its_workstation_count()
    {
        var env = CreateEnv();
        var kho = CreateTemplate(env, "kho", C);
        var packing = CreateTemplate(env, "Dong goi", A, B);
        Assert.AreEqual(2, env.Service.GetTemplates(Env.View1).Value!.Count, "listed right after it was created");
        _ = CreateTemplate(env, "Bao tri", D);
        _ = CreateLinked(env, "WS-0001", packing.Id);
        _ = CreateLinked(env, "WS-0002", packing.Id);
        _ = CreateLinked(env, "WS-0003", kho.Id);

        var result = env.Service.GetTemplates(Env.View1);

        Assert.IsTrue(result.Successful);
        var templates = result.Value!;
        CollectionAssert.AreEqual(new[] { "Bao tri", "Dong goi", "kho" }, templates.Select(info => info.Template.Name).ToArray(), "by name regardless of the case");
        CollectionAssert.AreEqual(new[] { 0, 2, 1 }, templates.Select(info => info.WorkstationCount).ToArray());
        CollectionAssert.AreEqual(new[] { A, B }, templates[1].Template.ErrorCodeIds);
        Assert.AreEqual(Reasons.FORBIDDEN, env.Service.GetTemplates(Env.Op1).Reason, "needs Read");
    }

    [TestMethod]
    public void UT_TPL_02_The_name_is_required_at_most_100_characters_and_unique_regardless_of_the_case()
    {
        var env = CreateEnv();
        _ = CreateTemplate(env, PACKING, A);

        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t1", string.Empty, [A]), Fields.NAME, Keys.TEMPLATE_NAME_REQUIRED);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t2", "   ", [A]), Fields.NAME, Keys.TEMPLATE_NAME_REQUIRED);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t3", null, [A]), Fields.NAME, Keys.TEMPLATE_NAME_REQUIRED);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t4", new string('x', 101), [A]), Fields.NAME, Keys.TEMPLATE_NAME_TOO_LONG);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t5", " đóng GÓI ", [A]), Fields.NAME, Keys.TEMPLATE_NAME_EXISTS);
        Assert.AreEqual(1, env.Templates.Count, "no template was created");

        var hundred = env.Service.CreateTemplate(Env.Mgr1, "t6", $"  {new string('x', 100)}  ", [A]);
        Assert.IsTrue(hundred.Successful, hundred.Reason);
        Assert.AreEqual(100, hundred.Value!.Template.Name.Length, "trimmed");
    }

    [TestMethod]
    public void UT_TPL_03_A_template_has_1_to_8_active_codes()
    {
        var env = CreateEnv();
        DeactivateK(env);
        var nine = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in nine)
        {
            env.CatalogStorage.Codes[id] = new ErrorCode { Id = id, Code = $"N-{id:N}", Title = "N", Active = true };
        }

        env.Build();

        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t1", PACKING, []), Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_REQUIRED);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t2", PACKING, null), Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_REQUIRED);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t3", PACKING, nine), Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_TOO_MANY);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t4", PACKING, [A, K]), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        AssertRejected(env.Service.CreateTemplate(Env.Mgr1, "t5", PACKING, [Guid.NewGuid()]), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        Assert.AreEqual(0, env.Templates.Count);

        var eight = env.Service.CreateTemplate(Env.Mgr1, "t6", PACKING, [.. nine.Take(8), nine[0]]);
        Assert.IsTrue(eight.Successful, "8 codes, a duplicate is dropped");
        Assert.AreEqual(8, eight.Value!.Template.ErrorCodeIds.Count);
    }

    [TestMethod]
    public void UT_TPL_04_A_resent_create_returns_the_same_template_as_duplicate()
    {
        var env = CreateEnv();

        var first = env.Service.CreateTemplate(Env.Mgr1, "t1", PACKING, [A]);
        var writes = env.Store.Writes;
        var resent = env.Service.CreateTemplate(Env.Mgr1, "t1", PACKING, [A]);

        Assert.IsTrue(first.Successful);
        Assert.IsFalse(first.Value!.Duplicate);
        Assert.IsTrue(resent.Successful, "not NAME_EXISTS");
        Assert.IsTrue(resent.Value!.Duplicate);
        Assert.AreEqual(first.Value.Template.Id, resent.Value.Template.Id);
        Assert.AreEqual(1, env.Templates.Count);
        Assert.AreEqual(writes, env.Store.Writes, "not written again");

        env.Build();
        Assert.IsTrue(env.Service.CreateTemplate(Env.Mgr1, "t1", PACKING, [A]).Value!.Duplicate, "the request ids are rebuilt from ILP after a restart");
    }

    [TestMethod]
    public void UT_TPL_05_A_rename_writes_no_workstation_but_reports_them_and_the_name_stays_unique()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        _ = CreateTemplate(env, "Kho", C);
        var first = CreateLinked(env, "WS-0001", template.Id);
        var second = CreateLinked(env, "WS-0002", template.Id);
        var manual = CreateManual(env, "WS-0003", A);
        env.Changes.Clear();
        var writes = env.Store.Writes;

        var renamed = env.Service.UpdateTemplate(Env.Mgr2, template.Id, "Kho lạnh", null);

        Assert.IsTrue(renamed.Successful, renamed.Reason);
        Assert.AreEqual("Kho lạnh", renamed.Value!.Template.Name);
        Assert.AreEqual(0, renamed.Value.AffectedWorkstationIds.Count);
        Assert.AreEqual(2, renamed.Value.WorkstationCount);
        Assert.AreEqual("Kho lạnh", GetTemplate(env, template.Id).Name);
        Assert.AreEqual(0, env.Store.TemplateChanges.Single().Workstations.Count, "only the template is written");
        Assert.AreEqual(writes + 1, env.Store.Writes);
        foreach (var workstation in new[] { first, second })
        {
            var stored = Get(env, workstation.Id);
            Assert.AreEqual(workstation.Version, stored.Version, "not written (BR-13)");
            Assert.AreEqual(workstation.History.Count, stored.History.Count, "no history entry (BR-13)");
        }

        CollectionAssert.AreEquivalent(new[] { first.Id, second.Id }, env.Changes.Select(change => change.Id).ToArray(), "every workstation using it is reported again, the others not");
        Assert.IsTrue(env.Changes.All(change => change.Type == WorkstationChangeType.Updated));
        Assert.IsFalse(env.Changes.Any(change => change.Id == manual.Id));

        AssertRejected(env.Service.UpdateTemplate(Env.Mgr2, template.Id, " kho ", null), Fields.NAME, Keys.TEMPLATE_NAME_EXISTS);
        Assert.IsTrue(env.Service.UpdateTemplate(Env.Mgr2, template.Id, "KHO LẠNH", null).Successful, "its own name in another case is fine");
    }

    [TestMethod]
    public void UT_TPL_06_A_template_keeps_its_deactivated_code_but_takes_no_new_one_and_never_none()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, K);
        DeactivateK(env);

        var withE = env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, K, E]);
        Assert.IsTrue(withE.Successful, $"{withE.Reason} {string.Join(", ", withE.ValidationErrors)}");
        CollectionAssert.AreEqual(new[] { A, K, E }, GetTemplate(env, template.Id).ErrorCodeIds);

        AssertRejected(env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, K, E, K2]), Fields.ERROR_CODE_IDS, Keys.ERROR_CODE_UNKNOWN);
        AssertRejected(env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, []), Fields.ERROR_CODE_IDS, Keys.TEMPLATE_ERROR_CODES_REQUIRED);
        CollectionAssert.AreEqual(new[] { A, K, E }, GetTemplate(env, template.Id).ErrorCodeIds, "unchanged");
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.UpdateTemplate(Env.Mgr2, Guid.NewGuid(), null, [A]).Reason);
    }

    // ---- UT-PRP: a change of the template reaches its workstations ----

    [TestMethod]
    public void UT_PRP_01_New_codes_of_a_template_are_written_to_every_workstation_using_it_with_history_and_push()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var first = CreateLinked(env, "WS-0001", template.Id);
        var second = CreateLinked(env, "WS-0002", template.Id);
        var manual = CreateManual(env, "WS-0003", A, B);
        var websocket = Guid.NewGuid();
        Assert.IsTrue(env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "s"), websocket)["Successful"]!.Value<bool>());
        env.Clock.UtcNowMs += 60_000;

        var result = env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, C]);

        Assert.IsTrue(result.Successful, result.Reason);
        CollectionAssert.AreEquivalent(new[] { first.Id, second.Id }, result.Value!.AffectedWorkstationIds.ToArray());
        CollectionAssert.AreEqual(new[] { A, C }, GetTemplate(env, template.Id).ErrorCodeIds);
        Assert.AreEqual(2L, GetTemplate(env, template.Id).Version);
        foreach (var workstation in new[] { first, second })
        {
            var stored = Get(env, workstation.Id);
            CollectionAssert.AreEqual(new[] { A, C }, stored.ErrorCodeIds);
            Assert.AreEqual(template.Id, stored.TemplateId);
            Assert.AreEqual(workstation.Version + 1, stored.Version);
            Assert.AreEqual(workstation.EditVersion, stored.EditVersion, "kept (05 ADR-03)");
            Assert.AreEqual(Env.Mgr2, stored.ChangedBy);
            var entry = stored.History[^1];
            Assert.AreEqual("mgr2", entry.UserName, "the user who changed the template");
            Assert.AreEqual(env.Clock.UtcNowMs, entry.PerformedAt);
            var changes = ChangesOf(entry);
            CollectionAssert.AreEquivalent(new[] { H.ERROR_CODES, H.TEMPLATE_SOURCE }, changes.Keys.ToArray());
            Assert.AreEqual(("E-A, E-B", "E-A, E-C"), changes[H.ERROR_CODES]);
            Assert.AreEqual((string.Empty, PACKING), changes[H.TEMPLATE_SOURCE]);
            CollectionAssert.AreEqual(new[] { A, C }, env.Store.Records[workstation.Id].ErrorCodeIds, "written to the store");
        }

        var unchanged = Get(env, manual.Id);
        Assert.AreEqual(manual.Version, unchanged.Version, "a workstation by hand with the same codes is not touched");
        CollectionAssert.AreEqual(new[] { A, B }, unchanged.ErrorCodeIds);

        var pushes = env.Sender.Sent.Where(sent => sent.WebsocketId == websocket).Select(sent => (JObject)sent.Message.Single()).ToList();
        Assert.AreEqual(2, pushes.Count);
        Assert.IsTrue(pushes.All(push => push["ChangeType"]!.Value<string>() == "Updated"));
        Assert.IsTrue(pushes.All(push => push["Workstation"]![Fields.ERROR_CODE_IDS]!.Values<string>().SequenceEqual(new[] { A.ToString(), C.ToString() })));
    }

    [TestMethod]
    public void UT_PRP_03_A_failed_write_changes_neither_the_template_nor_its_workstations()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var first = CreateLinked(env, "WS-0001", template.Id);
        var second = CreateLinked(env, "WS-0002", template.Id);
        env.Changes.Clear();
        env.Store.FailWrites = true;

        var result = env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, C]);

        Assert.AreEqual(Reasons.UNAVAILABLE, result.Reason);
        Assert.AreEqual(2, env.Store.TemplateChanges.Single().Workstations.Count, "one attempt with the template and both workstations");
        CollectionAssert.AreEqual(new[] { A, B }, GetTemplate(env, template.Id).ErrorCodeIds);
        CollectionAssert.AreEqual(new[] { A, B }, env.Store.Templates[template.Id].ErrorCodeIds);
        foreach (var workstation in new[] { first, second })
        {
            var stored = Get(env, workstation.Id);
            CollectionAssert.AreEqual(new[] { A, B }, stored.ErrorCodeIds);
            Assert.AreEqual(workstation.Version, stored.Version);
            Assert.AreEqual(workstation.History.Count, stored.History.Count);
            CollectionAssert.AreEqual(new[] { A, B }, env.Store.Records[workstation.Id].ErrorCodeIds);
        }

        Assert.AreEqual(0, env.Changes.Count, "no observer is told");
        Assert.AreEqual(0, env.Sender.Sent.Count, "nothing is pushed");
    }

    [TestMethod]
    public void UT_PRP_04_Deleting_a_template_leaves_its_workstations_by_hand_with_their_codes()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, C);
        var first = CreateLinked(env, "WS-0001", template.Id);
        var second = CreateLinked(env, "WS-0002", template.Id);
        env.Changes.Clear();

        var result = env.Service.DeleteTemplate(Env.Mgr2, template.Id);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(template.Id, result.Value!.TemplateId);
        CollectionAssert.AreEquivalent(new[] { first.Id, second.Id }, result.Value.AffectedWorkstationIds.ToArray());
        Assert.IsFalse(env.Templates.TryGet(template.Id, out _));
        Assert.IsFalse(env.Store.Templates.ContainsKey(template.Id));
        Assert.AreEqual(0, env.Service.GetTemplates(Env.View1).Value!.Count);
        Assert.IsTrue(env.Store.TemplateChanges.Single().Delete);
        foreach (var workstation in new[] { first, second })
        {
            var stored = Get(env, workstation.Id);
            Assert.IsNull(stored.TemplateId);
            CollectionAssert.AreEqual(new[] { A, C }, stored.ErrorCodeIds, "the codes are kept (BR-12)");
            Assert.AreEqual(workstation.Version + 1, stored.Version);
            Assert.AreEqual(workstation.EditVersion, stored.EditVersion);
            var entry = stored.History[^1];
            Assert.AreEqual("mgr2", entry.UserName);
            CollectionAssert.AreEquivalent(new[] { H.TEMPLATE }, ChangesOf(entry).Keys.ToArray());
            Assert.AreEqual((PACKING, string.Empty), ChangesOf(entry)[H.TEMPLATE]);
        }

        Assert.AreEqual(2, env.Changes.Count);
        Assert.AreEqual(Reasons.NOT_FOUND, env.Service.DeleteTemplate(Env.Mgr2, template.Id).Reason, "already deleted");
    }

    [TestMethod]
    public void UT_PRP_05_A_failed_delete_changes_nothing()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, C);
        var first = CreateLinked(env, "WS-0001", template.Id);
        var second = CreateLinked(env, "WS-0002", template.Id);
        env.Changes.Clear();
        env.Store.FailWrites = true;

        Assert.AreEqual(Reasons.UNAVAILABLE, env.Service.DeleteTemplate(Env.Mgr2, template.Id).Reason);

        Assert.AreEqual(PACKING, GetTemplate(env, template.Id).Name);
        Assert.IsTrue(env.Store.Templates.ContainsKey(template.Id));
        foreach (var workstation in new[] { first, second })
        {
            var stored = Get(env, workstation.Id);
            Assert.AreEqual(template.Id, stored.TemplateId);
            Assert.AreEqual(workstation.Version, stored.Version);
            Assert.AreEqual(workstation.History.Count, stored.History.Count);
            Assert.AreEqual(template.Id, env.Store.Records[workstation.Id].TemplateId);
        }

        Assert.AreEqual(2, env.Index.CountLinkedTo(template.Id));
        Assert.AreEqual(0, env.Changes.Count);
    }

    [TestMethod]
    public void UT_PRP_06_Two_changes_of_a_template_one_after_the_other_the_later_wins_and_both_are_in_the_history()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var workstation = CreateLinked(env, "WS-0001", template.Id);

        Assert.IsTrue(env.Service.UpdateTemplate(Env.Mgr1, template.Id, null, [A]).Successful);
        env.Clock.UtcNowMs += 1000;
        Assert.IsTrue(env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [B]).Successful, "no version check for templates (EX-14)");

        CollectionAssert.AreEqual(new[] { B }, GetTemplate(env, template.Id).ErrorCodeIds);
        var stored = Get(env, workstation.Id);
        CollectionAssert.AreEqual(new[] { B }, stored.ErrorCodeIds);
        var entries = stored.History.Skip(workstation.History.Count).ToList();
        CollectionAssert.AreEqual(new[] { "mgr1", "mgr2" }, entries.Select(entry => entry.UserName).ToArray());
        Assert.AreEqual(("E-A, E-B", "E-A"), ChangesOf(entries[0])[H.ERROR_CODES]);
        Assert.AreEqual(("E-A", "E-B"), ChangesOf(entries[1])[H.ERROR_CODES]);
    }

    [TestMethod]
    public void UT_PRP_07_A_window_opened_before_the_template_changed_still_saves_but_a_change_of_another_user_is_a_conflict()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        var workstation = CreateLinked(env, "WS-0001", template.Id);
        var openedAt = workstation.Version;

        Assert.IsTrue(env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, C]).Successful);
        Assert.AreEqual(openedAt + 1, Get(env, workstation.Id).Version);

        // the window sends the template, no codes, and the version it was opened with (07 §2.3)
        var saved = env.Service.Update(Env.Mgr1, "u1", workstation.Id, openedAt, new WorkstationInput { TemplateSent = true, TemplateId = template.Id, Name = "Pack 3" });

        Assert.IsTrue(saved.Successful, saved.Reason);
        Assert.AreEqual("Pack 3", saved.Value!.Name);
        Assert.AreEqual(template.Id, saved.Value.TemplateId);
        CollectionAssert.AreEqual(new[] { A, C }, saved.Value.ErrorCodeIds, "the new codes of the template, not the ones the window had");
        Assert.AreEqual(saved.Value.Version, saved.Value.EditVersion);

        // a real change of another user in between is still a conflict, so is a version from the future
        var other = env.Service.Update(Env.Mgr2, "u2", workstation.Id, saved.Value.Version, new WorkstationInput { Description = "other" });
        Assert.IsTrue(other.Successful, other.Reason);
        var conflict = env.Service.Update(Env.Mgr1, "u3", workstation.Id, saved.Value.Version, new WorkstationInput { Name = "late" });
        Assert.AreEqual(Reasons.CONFLICT, conflict.Reason);
        Assert.AreEqual("mgr2", conflict.ConflictByName);
        Assert.AreEqual(Reasons.CONFLICT, env.Service.Update(Env.Mgr1, "u4", workstation.Id, other.Value!.Version + 1, new WorkstationInput { Name = "x" }).Reason);
    }

    [TestMethod]
    public void UT_PRP_08_A_template_of_200_workstations_is_written_in_one_go()
    {
        var env = CreateEnv();
        var template = CreateTemplate(env, PACKING, A, B);
        for (var i = 0; i < 200; i++)
        {
            _ = CreateLinked(env, $"WS-{i:0000}", template.Id);
        }

        var stopwatch = Stopwatch.StartNew();
        var result = env.Service.UpdateTemplate(Env.Mgr2, template.Id, null, [A, C]);
        stopwatch.Stop();

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(200, result.Value!.AffectedWorkstationIds.Count);
        var write = env.Store.TemplateChanges.Single();
        Assert.AreEqual(200, write.Workstations.Count, "the template and its 200 workstations in one write (one change request)");
        Assert.IsTrue(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"took {stopwatch.Elapsed.TotalMilliseconds} ms");
        Assert.AreEqual(200, env.Index.GetLinkedTo(template.Id).Count(workstation => workstation.ErrorCodeIds.SequenceEqual(new[] { A, C })));
    }
}
