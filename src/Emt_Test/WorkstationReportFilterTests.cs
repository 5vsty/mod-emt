using FSDEV.Common.Translations;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using P = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// The error part of EMT and the workstation part wired together on one catalog, as in <see cref="Emt_Server.EmtServer"/> (FEATURE-2026-003).
/// Data as in 04: SCAN-01, PRN-02, NET-03, HALL-99 and "other"; anna, ben and chris only report errors, lars manages and reports errors,
/// mia configures the workstations.
/// </summary>
internal sealed class ReportFilterEnvironment
{
    public static readonly Guid Anna = TestEnvironment.Anna;
    public static readonly Guid Chris = TestEnvironment.Chris;
    public static readonly Guid Dora = TestEnvironment.Dora;
    public static readonly Guid Ben = Guid.Parse("a0000000-0000-0000-0000-000000000101");
    public static readonly Guid Lars = Guid.Parse("a0000000-0000-0000-0000-000000000102");
    public static readonly Guid Mia = Guid.Parse("a0000000-0000-0000-0000-000000000103");
    public static readonly Guid Other = Guid.Parse(Constants.Catalog.OTHER_CODE_ID);

    public TestEnvironment Emt { get; } = new();
    public FakeWorkstationStore Store { get; } = new();
    public WorkstationIndex Index { get; private set; } = null!;
    public WorkstationService Workstations { get; private set; } = null!;
    public Emt_Server.MessageHandler.MessageHandler Handler { get; private set; } = null!;

    public Guid Scan => Emt.ScanCode;
    public Guid Prn { get; }
    public Guid Net { get; }
    public Guid Hall { get; }

    public ReportFilterEnvironment()
    {
        Emt.Source.Users.Add(new EmtUser(Ben, "ben-ws"));
        Emt.Source.Users.Add(new EmtUser(Lars, "lars"));
        Emt.Source.Users.Add(new EmtUser(Mia, "mia"));
        Emt.Source.Grant(Constants.Permissions.REPORT_ERRORS, Ben);
        Emt.Source.Grant(Constants.Permissions.REPORT_ERRORS, Lars);
        Emt.Source.Grant(Constants.Permissions.MANAGE_ERRORS, Lars);
        foreach (var permission in P.ALL)
        {
            Emt.Source.Grant(permission, Mia);
        }

        Prn = Emt.EnsureCode("PRN-02", "Drucker druckt nicht", Severity.Error, true);
        Net = Emt.EnsureCode("NET-03", "Netzwerk weg", Severity.Error, true);
        Hall = Emt.EnsureCode("HALL-99", "Halle", Severity.Info, true);

        Wire();
    }

    /// <summary>Starts the workstation part again on the same storage and hands its scope to the error service, as the EMT start does.</summary>
    public void Wire()
    {
        Index = new WorkstationIndex();
        Assert.IsTrue(Store.TryLoadAll(out var records));
        Index.Load(records);
        Workstations = new WorkstationService(Store, Index, Emt.Permissions, WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson()), Emt.Clock, Emt.Catalog);
        Emt.Errors.UseReportCodeScope(new WorkstationReportScope(Index, WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson())));
        Handler = new Emt_Server.MessageHandler.MessageHandler(Emt.Errors, Emt.Admin, Emt.MyErrors);
        Handler.RegisterHandlers();
    }

    public WorkstationRecord CreateWorkstation(string code, Guid? user, params Guid[] codes)
    {
        var result = Workstations.Create(Mia, Guid.NewGuid().ToString(), new WorkstationInput { Code = code, ErrorCodeIds = [.. codes], CurrentUserSent = user is not null, CurrentUserId = user });
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Workstation;
    }

    public WorkstationRecord UpdateWorkstation(WorkstationRecord workstation, WorkstationInput input)
    {
        Assert.IsTrue(Index.TryGet(workstation.Id, out var current));
        var result = Workstations.Update(Mia, Guid.NewGuid().ToString(), workstation.Id, current.Version, input);
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!;
    }

    public WorkstationRecord SetCodes(WorkstationRecord workstation, params Guid[] codes) => UpdateWorkstation(workstation, new WorkstationInput { ErrorCodeIds = [.. codes] });

    /// <summary>Codes saved before the limit of 8 per workstation existed, put on the store directly (the service rejects them).</summary>
    public void SeedCodes(WorkstationRecord workstation, params Guid[] codes)
    {
        Store.Records[workstation.Id].ErrorCodeIds = [.. codes];
        Wire();
    }

    /// <summary>A workstation written before BR-02 existed, put on the store directly; call <see cref="Wire"/> after.</summary>
    public WorkstationRecord Seed(string code, Guid? user, bool active, params Guid[] codes)
    {
        var record = new WorkstationRecord
        {
            Id = Guid.NewGuid(), Code = code, CodeKey = CodeNormalizer.ToKey(code), Active = active, CurrentUserId = user, ErrorCodeIds = [.. codes],
            CreatedBy = Mia, CreatedByName = "mia", ChangedBy = Mia, ChangedByName = "mia", Version = 1, CreateRequestId = Guid.NewGuid().ToString(),
        };
        Store.Records[record.Id] = record;
        return record;
    }

    public void SetCodeActive(Guid codeId, bool active)
    {
        Assert.IsTrue(Emt.Catalog.TryGet(codeId, out var code));
        var result = Emt.Catalog.Save(code.Id, code.Version, code.Code, code.Title, code.Description, code.Instructions, code.Group, code.DefaultSeverity.ToWire(), active, "fay", Emt.Clock.UtcNowMs);
        Assert.IsTrue(result.Successful, result.Reason);
    }

    public ReportFormData Form(Guid user)
    {
        var result = Emt.Errors.GetReportFormData(user);
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!;
    }

    /// <summary>The codes of the form without the "other" code, which every form has as its last one (FEATURE-2026-007).</summary>
    public static List<string> CodesOf(ReportFormData form) => form.Codes.Where(code => !code.IsOther).Select(code => code.Code).ToList();

    /// <summary>The codes of the form without a scope: the first MAX_REPORT_CODES active codes by code, and the "other" code last (FEATURE-2026-007).</summary>
    public List<Guid> UnscopedIds() => Emt.Catalog.GetActiveForReport().Where(code => !code.IsOther).OrderBy(code => code.Code, StringComparer.Ordinal).Take(Constants.Limits.MAX_REPORT_CODES).Select(code => code.Id).Append(Other).ToList();

    public OperationResult<SubmitResult> Submit(Guid user, Guid code, Guid? clientRequestId = null) =>
        Emt.Errors.Submit(user, clientRequestId ?? Guid.NewGuid(), TestEnvironment.Hall1, code, "Test");

    public JObject Send(Guid user, JObject message)
    {
        var context = TestEnvironment.CreateContext(user, message);
        Handler.HandleMessage(context);
        return (JObject)context.ResponseQueue.Single()[0];
    }

    public static JObject FormRequest() => new() { ["ID"] = Constants.Frontend.EMT_GUID, [Constants.Frontend.Requests.GET_REPORT_FORM_DATA] = string.Empty, ["RequestId"] = "r1" };

    public static JObject SubmitRequest(Guid code) => new()
    {
        ["ID"] = Constants.Frontend.EMT_GUID,
        [Constants.Frontend.Requests.SUBMIT_ERROR] = string.Empty,
        ["ClientRequestId"] = Guid.NewGuid().ToString(),
        ["LocationId"] = TestEnvironment.Hall1,
        ["ErrorCodeId"] = code.ToString(),
        ["Description"] = "direct",
    };

    /// <summary>A workstation module started on a fake ILP; <paramref name="usable"/> false = the workstations cannot be read (like UT_ISO_01).</summary>
    public WorkstationModule StartModule(bool usable)
    {
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.ROOT));
        ilp.Put(usable
            ? new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.WORKSTATIONS)
            : new StringState(WorkstationConstants.Paths.WORKSTATIONS, "wrong type"));
        return WorkstationModule.Build(ilp, new FakeFesClient(), Emt.Permissions, WorkstationTestEnvironment.ConfigJson(), 1000, new Translations("none"), Emt.Clock, Emt.Catalog)!;
    }
}

/// <summary>
/// A user at a workstation reports from the codes of the workstation only (FEATURE-2026-003, UT-WRF-01…18 of 08). Without a scope the form
/// and the report work as before; those tests are the ones of FEATURE-2026-001 and stay unchanged.
/// </summary>
[TestClass]
public class WorkstationReportFilterTests
{
    private static ReportFilterEnvironment CreateEnv(out WorkstationRecord wsA, out WorkstationRecord wsB)
    {
        var env = new ReportFilterEnvironment();
        wsA = env.CreateWorkstation("WS-A", ReportFilterEnvironment.Anna, env.Scan, env.Prn);
        wsB = env.CreateWorkstation("WS-B", ReportFilterEnvironment.Ben, env.Net);
        return env;
    }

    private static void AssertLikeBefore(ReportFilterEnvironment env, Guid user)
    {
        var form = env.Form(user);
        CollectionAssert.AreEqual(env.UnscopedIds(), form.Codes.Select(code => code.Id).ToList(), "the same codes in the same order as without workstations");
        Assert.IsFalse(form.WorkstationScoped);
        Assert.IsFalse(form.NoActiveCodes);
    }

    [TestMethod]
    public void UT_WRF_01_A_user_at_a_workstation_gets_the_codes_of_the_workstation_without_any_workstation_permission()
    {
        var env = CreateEnv(out _, out _);

        var form = env.Form(ReportFilterEnvironment.Anna);

        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(form), "sorted by code");
        Assert.IsTrue(form.WorkstationScoped);
        Assert.IsFalse(form.NoActiveCodes);
        // FEATURE-2026-006 (FR-02): the workstation of the user replaces the location
        Assert.IsNotNull(form.Workstation);
        Assert.IsFalse(form.LocationEnabled);
        Assert.AreEqual(0, form.Locations.Count);
        Assert.IsFalse(P.ALL.Any(permission => env.Emt.Permissions.HasPermission(ReportFilterEnvironment.Anna, permission)), "anna has no workstation permission (BR-11)");
    }

    [TestMethod]
    public void UT_WRF_02_A_user_at_no_workstation_gets_every_code_as_before()
    {
        var env = CreateEnv(out _, out _);

        AssertLikeBefore(env, ReportFilterEnvironment.Chris);
        Assert.IsTrue(env.Form(ReportFilterEnvironment.Chris).Codes[^1].IsOther, "\"other\" is the last code");
    }

    [TestMethod]
    public void UT_WRF_03_An_inactive_workstation_does_not_limit_its_user()
    {
        var env = CreateEnv(out var wsA, out _);

        _ = env.UpdateWorkstation(wsA, new WorkstationInput { Active = false });

        AssertLikeBefore(env, ReportFilterEnvironment.Anna);
    }

    [TestMethod]
    public void UT_WRF_04_A_deleted_workstation_does_not_limit_its_user()
    {
        var env = CreateEnv(out var wsA, out _);

        Assert.IsTrue(env.Workstations.Delete(ReportFilterEnvironment.Mia, wsA.Id).Successful);

        AssertLikeBefore(env, ReportFilterEnvironment.Anna);
    }

    [TestMethod]
    public void UT_WRF_05_Disabled_workstations_filter_nothing_and_a_running_module_gives_its_own_scope()
    {
        var env = CreateEnv(out _, out _);
        var module = env.StartModule(usable: true);
        Assert.IsNotNull(module.Service);

        Assert.IsNull(WorkstationReportScope.Choose(false, module), "disabled: no scope even though the module could run");
        Assert.IsNull(WorkstationReportScope.Choose(false, null));

        var scope = WorkstationReportScope.Choose(true, module);
        Assert.IsNotNull(scope);
        Assert.AreSame(module.ReportScope, scope);
        Assert.IsInstanceOfType<WorkstationReportScope>(scope);

        // the scope reads the index of the module's own service
        Assert.AreEqual(ReportScopeKind.All, scope.GetFor(ReportFilterEnvironment.Chris).Kind);
        Assert.IsTrue(module.Service!.Create(ReportFilterEnvironment.Mia, "m1", new WorkstationInput { Code = "WS-M", ErrorCodeIds = [env.Scan], CurrentUserSent = true, CurrentUserId = ReportFilterEnvironment.Chris }).Successful);
        var assigned = scope.GetFor(ReportFilterEnvironment.Chris);
        Assert.AreEqual(ReportScopeKind.Assigned, assigned.Kind);
        CollectionAssert.AreEqual(new[] { env.Scan }, assigned.CodeIds.ToArray());

        // a restart with Workstation.Enabled false: the error service gets no scope and the assignments of WS-A are not looked at
        env.Emt.Build();
        AssertLikeBefore(env, ReportFilterEnvironment.Anna);
    }

    [TestMethod]
    public void UT_WRF_06_A_workstation_without_codes_gives_a_scoped_form_with_the_other_code_only()
    {
        var env = CreateEnv(out _, out var wsB);
        _ = env.SetCodes(wsB);

        var form = env.Form(ReportFilterEnvironment.Ben);

        Assert.AreEqual(0, ReportFilterEnvironment.CodesOf(form).Count);
        Assert.IsTrue(form.Codes.Single().IsOther, "FEATURE-2026-007: \"other\" is always there");
        Assert.IsTrue(form.NoActiveCodes);
        Assert.IsTrue(form.WorkstationScoped);
    }

    [TestMethod]
    public void UT_WRF_07_Deactivated_and_removed_codes_of_the_workstation_are_not_offered_and_other_always_is()
    {
        var env = CreateEnv(out var wsA, out _);
        var removed = env.Emt.EnsureCode("TMP-01", "Temporary", Severity.Info, true);
        _ = env.SetCodes(wsA, env.Scan, env.Prn, ReportFilterEnvironment.Other, removed);
        Assert.IsTrue(env.Emt.Admin.DeleteCode(TestEnvironment.Fay, removed).Successful);
        env.SetCodeActive(env.Prn, false);

        var form = env.Form(ReportFilterEnvironment.Anna);

        CollectionAssert.AreEqual(new[] { "SCAN-01" }, ReportFilterEnvironment.CodesOf(form));
        Assert.IsTrue(form.WorkstationScoped);
        Assert.IsTrue(form.Codes[^1].IsOther, "\"other\" is the last one, also at a workstation");
        Assert.IsTrue(env.Submit(ReportFilterEnvironment.Anna, ReportFilterEnvironment.Other).Successful, "and it can be reported at a workstation");

        // WS-B only has NET-03, which is deactivated
        env.SetCodeActive(env.Net, false);
        var ben = env.Form(ReportFilterEnvironment.Ben);
        Assert.AreEqual(0, ReportFilterEnvironment.CodesOf(ben).Count);
        Assert.IsTrue(ben.NoActiveCodes);
        Assert.IsTrue(ben.WorkstationScoped);
    }

    [TestMethod]
    public void UT_WRF_08_A_code_not_assigned_is_rejected_and_nothing_is_created_or_reported()
    {
        var env = CreateEnv(out _, out _);

        var result = env.Submit(ReportFilterEnvironment.Anna, env.Hall);

        Assert.AreEqual(Reasons.ERROR_CODE_NOT_ASSIGNED, result.Reason);
        Assert.AreEqual(0, env.Emt.Index.Count);
        Assert.AreEqual(0, env.Emt.Store.CreateCalls, "nothing written");
        Assert.AreEqual(0, env.Emt.Observer.Changes.Count, "no observer (tables, notifications) is told");
        Assert.AreEqual(0, env.Emt.Sender.Sent.Count, "no push");
        Assert.AreEqual("EMT-000001", env.Submit(ReportFilterEnvironment.Anna, env.Scan).Value!.Error.ErrorNumber, "no number was used up");
    }

    [TestMethod]
    public void UT_WRF_09_Through_the_message_handler_the_form_is_scoped_and_a_direct_report_is_rejected()
    {
        var env = CreateEnv(out _, out _);

        var rejected = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.SubmitRequest(env.Hall));
        Assert.IsFalse(rejected["Successful"]!.Value<bool>());
        Assert.AreEqual("ErrorCodeNotAssigned", rejected["Reason"]!.Value<string>());
        Assert.AreEqual(0, env.Emt.Index.Count);

        var form = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.FormRequest());
        Assert.IsTrue(form["Successful"]!.Value<bool>());
        Assert.AreEqual(JTokenType.Boolean, form["WorkstationScoped"]!.Type);
        Assert.IsTrue(form["WorkstationScoped"]!.Value<bool>());
        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01", Constants.Catalog.OTHER_CODE }, form["ErrorCodes"]!.Select(code => code["Code"]!.Value<string>()).ToArray(), "the codes of the workstation by code, and \"other\" last (FEATURE-2026-007)");
        CollectionAssert.AreEqual(new[] { false, false, true }, form["ErrorCodes"]!.Select(code => code["IsOther"]!.Value<bool>()).ToArray());
        Assert.AreEqual(Constants.Catalog.OTHER_CODE_ID, form["ErrorCodes"]![2]!["ErrorCodeId"]!.Value<string>());

        var chris = env.Send(ReportFilterEnvironment.Chris, ReportFilterEnvironment.FormRequest());
        Assert.AreEqual(JTokenType.Boolean, chris["WorkstationScoped"]!.Type, "always sent");
        Assert.IsFalse(chris["WorkstationScoped"]!.Value<bool>());
    }


    [TestMethod]
    public void UT_WRF_10b_A_workstation_with_more_than_8_codes_gets_the_first_8_by_code_and_other()
    {
        var env = CreateEnv(out var wsA, out _);
        var ids = Enumerable.Range(1, 11).Select(number => env.Emt.EnsureCode($"K-{number:00}", $"Code {number}", Severity.Info, true)).ToArray();
        env.SeedCodes(wsA, ids);

        var form = env.Form(ReportFilterEnvironment.Anna);

        CollectionAssert.AreEqual(Enumerable.Range(1, 8).Select(number => $"K-{number:00}").ToArray(), ReportFilterEnvironment.CodesOf(form));
        Assert.AreEqual(9, form.Codes.Count);
        Assert.IsTrue(form.Codes[^1].IsOther, "other is the ninth, last tile");
        Assert.IsTrue(form.WorkstationScoped);
        Assert.IsFalse(form.NoActiveCodes);
        Assert.AreEqual(Reasons.ERROR_CODE_NOT_ASSIGNED, env.Submit(ReportFilterEnvironment.Anna, env.Scan).Reason, "a code that is not assigned to the workstation is still refused");
    }

    [TestMethod]
    public void UT_WRF_10d_The_8_codes_are_picked_in_the_natural_order_of_the_page_E2_comes_before_E10()
    {
        // errorCodeGrid.ts sorts with localeCompare(numeric); an ordinal pick would give E1, E10, E11, E2 ... E6 and the page would show a different set
        var env = CreateEnv(out var wsA, out _);
        var ids = Enumerable.Range(1, 11).Select(number => env.Emt.EnsureCode($"E{number}", $"Code {number}", Severity.Info, true)).ToArray();
        env.SeedCodes(wsA, ids);

        var form = env.Form(ReportFilterEnvironment.Anna);

        CollectionAssert.AreEqual(Enumerable.Range(1, 8).Select(number => $"E{number}").ToArray(), ReportFilterEnvironment.CodesOf(form));
        Assert.IsTrue(form.Codes[^1].IsOther);

        var withoutWorkstation = new ReportFilterEnvironment();
        foreach (var number in Enumerable.Range(1, 11))
        {
            _ = withoutWorkstation.Emt.EnsureCode($"E{number}", $"Code {number}", Severity.Info, true);
        }

        CollectionAssert.AreEqual(Enumerable.Range(1, 8).Select(number => $"E{number}").ToArray(), ReportFilterEnvironment.CodesOf(withoutWorkstation.Form(ReportFilterEnvironment.Chris)));
    }

    [TestMethod]
    public void UT_WRF_10e_The_natural_comparer_compares_numbers_as_numbers_and_ignores_case()
    {
        var sorted = new[] { "e10", "E2", "E1", "A-9", "a-10", "E01b" }.OrderBy(code => code, NaturalStringComparer.Instance).ToArray();

        CollectionAssert.AreEqual(new[] { "A-9", "a-10", "E1", "E01b", "E2", "e10" }, sorted);
    }

    [TestMethod]
    public void UT_WRF_10c_Without_the_workstation_feature_the_form_has_the_first_8_codes_by_code_and_other()
    {
        var env = new ReportFilterEnvironment();
        foreach (var number in Enumerable.Range(1, 11))
        {
            _ = env.Emt.EnsureCode($"A-{number:00}", $"Code {number}", Severity.Info, true);
        }

        var form = env.Form(ReportFilterEnvironment.Chris);

        Assert.IsFalse(form.WorkstationScoped);
        CollectionAssert.AreEqual(Enumerable.Range(1, 8).Select(number => $"A-{number:00}").ToArray(), ReportFilterEnvironment.CodesOf(form));
        Assert.IsTrue(form.Codes[^1].IsOther);
        Assert.AreEqual(9, form.Codes.Count);
    }
    [TestMethod]
    public void UT_WRF_10_A_changed_assignment_shows_at_the_next_load()
    {
        var env = CreateEnv(out var wsA, out _);

        _ = env.SetCodes(wsA, env.Scan, env.Prn, env.Net);
        CollectionAssert.AreEqual(new[] { "NET-03", "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)));

        _ = env.SetCodes(wsA, env.Scan);
        Assert.AreEqual(Reasons.ERROR_CODE_NOT_ASSIGNED, env.Submit(ReportFilterEnvironment.Anna, env.Prn).Reason);
        CollectionAssert.AreEqual(new[] { "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)));

        env.SetCodeActive(env.Scan, false);
        Assert.AreEqual(0, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)).Count);
        env.SetCodeActive(env.Scan, true);
        CollectionAssert.AreEqual(new[] { "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)), "an assigned code activated again is back");
    }

    [TestMethod]
    public void UT_WRF_11_A_user_on_two_active_workstations_of_old_data_gets_the_union()
    {
        var env = new ReportFilterEnvironment();
        _ = env.Seed("WS-A", ReportFilterEnvironment.Anna, true, env.Scan, env.Prn);
        _ = env.Seed("WS-D", ReportFilterEnvironment.Anna, true, env.Hall);
        env.Wire();

        CollectionAssert.AreEqual(new[] { "HALL-99", "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)));
        Assert.IsTrue(env.Submit(ReportFilterEnvironment.Anna, env.Hall).Successful);
    }

    [TestMethod]
    public void UT_WRF_12_A_report_at_a_workstation_creates_the_same_error_as_before_but_with_the_workstation_as_place_and_a_resend_stays_idempotent()
    {
        var env = CreateEnv(out var wsA, out _);
        var plain = new TestEnvironment();
        var clientRequestId = Guid.NewGuid();

        var result = env.Submit(ReportFilterEnvironment.Anna, env.Scan, clientRequestId);
        var before = plain.Errors.Submit(TestEnvironment.Anna, Guid.NewGuid(), TestEnvironment.Hall1, plain.ScanCode, "Test");

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.IsTrue(before.Successful, before.Reason);
        var error = result.Value!.Error;
        var expected = before.Value!.Error;
        Assert.AreEqual(ErrorStatus.New, error.Status);
        Assert.AreEqual(ReportFilterEnvironment.Anna, error.ReporterUserId);
        Assert.AreEqual(expected.Severity, error.Severity, "severity of the code");
        Assert.AreEqual(expected.ErrorCode, error.ErrorCode);
        Assert.AreEqual(expected.CodeTitle, error.CodeTitle);
        // FEATURE-2026-006 (BR-04): the workstation replaces the location, so these two differ from the error without workstation
        Assert.AreEqual(string.Empty, error.LocationId);
        Assert.AreEqual(wsA.Id, error.WorkstationId);
        Assert.AreEqual("WS-A", error.WorkstationCode);
        Assert.AreEqual(expected.Description, error.Description);
        Assert.AreEqual(expected.ReporterName, error.ReporterName);
        Assert.AreEqual(expected.Version, error.Version);
        Assert.AreEqual(expected.Events.Count, error.Events.Count);

        var json = error.ToSummaryJson(true);
        CollectionAssert.AreEquivalent(expected.ToSummaryJson(true).Properties().Select(property => property.Name).ToList(), json.Properties().Select(property => property.Name).ToList(), "the same fields");
        Assert.AreEqual(1, env.Emt.Observer.Changes.Count(change => change.Error.Id == error.Id && change.Type == ErrorChangeType.Created), "the observers (notifications) are told as before");
        Assert.IsTrue(env.Emt.Index.TryGet(error.Id, out _));

        // removed from the workstation afterwards: resending the same request still returns the error it created
        _ = env.SetCodes(wsA, env.Prn);
        var resent = env.Submit(ReportFilterEnvironment.Anna, env.Scan, clientRequestId);
        Assert.IsTrue(resent.Successful, resent.Reason);
        Assert.IsTrue(resent.Value!.Duplicate);
        Assert.AreEqual(error.Id, resent.Value.Error.Id);
        Assert.AreEqual(1, env.Emt.Index.Count);
    }

    [TestMethod]
    public void UT_WRF_13_An_error_of_a_code_removed_from_the_workstation_stays_visible_and_can_be_handled()
    {
        var env = CreateEnv(out var wsA, out _);
        var error = env.Submit(ReportFilterEnvironment.Anna, env.Prn).Value!.Error;

        _ = env.SetCodes(wsA, env.Scan);

        Assert.IsTrue(env.Emt.Index.TryGet(error.Id, out var stored));
        Assert.AreEqual(ErrorStatus.New, stored.Status);
        Assert.IsTrue(env.Emt.Errors.GetMyErrors(ReportFilterEnvironment.Anna).Value!.Any(mine => mine.Id == error.Id));
        var resolved = env.Emt.Errors.Resolve(ReportFilterEnvironment.Lars, error.Id, error.Version, null);
        Assert.IsTrue(resolved.Successful, resolved.Reason);
    }

    [TestMethod]
    public void UT_WRF_14_A_manager_at_a_workstation_reports_from_its_codes_and_still_sees_every_error()
    {
        var env = CreateEnv(out _, out _);
        _ = env.CreateWorkstation("WS-E", ReportFilterEnvironment.Lars, env.Net);

        CollectionAssert.AreEqual(new[] { "NET-03" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Lars)));

        var ofChris = env.Submit(ReportFilterEnvironment.Chris, env.Hall).Value!.Error;
        var ofAnna = env.Submit(ReportFilterEnvironment.Anna, env.Prn).Value!.Error;
        var ofLars = env.Submit(ReportFilterEnvironment.Lars, env.Net).Value!.Error;
        foreach (var error in new[] { ofChris, ofAnna, ofLars })
        {
            Assert.IsTrue(env.Emt.Index.TryGet(error.Id, out _), "the managers see every error, whoever reported it");
            Assert.IsTrue(env.Emt.Errors.GetDetail(ReportFilterEnvironment.Lars, error.Id).Successful);
        }
    }

    [TestMethod]
    public void UT_WRF_15_Enabled_but_unusable_workstations_make_form_and_report_unavailable_for_everybody()
    {
        var env = CreateEnv(out _, out _);
        var existing = env.Submit(ReportFilterEnvironment.Chris, env.Hall).Value!.Error;
        var unusable = env.StartModule(usable: false);
        Assert.IsNull(unusable.Service);
        Assert.IsNull(unusable.ReportScope);

        Assert.IsInstanceOfType<UnavailableReportScope>(WorkstationReportScope.Choose(true, null), "the module did not start at all");
        var scope = WorkstationReportScope.Choose(true, unusable);
        Assert.IsInstanceOfType<UnavailableReportScope>(scope);
        env.Emt.Errors.UseReportCodeScope(scope!);

        foreach (var user in new[] { ReportFilterEnvironment.Anna, ReportFilterEnvironment.Chris })
        {
            Assert.AreEqual(Reasons.UNAVAILABLE, env.Emt.Errors.GetReportFormData(user).Reason);
            Assert.AreEqual(Reasons.UNAVAILABLE, env.Submit(user, env.Scan).Reason);
        }

        var form = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.FormRequest());
        Assert.IsFalse(form["Successful"]!.Value<bool>());
        Assert.AreEqual("Unavailable", form["Reason"]!.Value<string>());
        Assert.AreEqual(Reasons.FORBIDDEN, env.Emt.Errors.GetReportFormData(ReportFilterEnvironment.Dora).Reason, "the permission is checked first");
        Assert.AreEqual(Reasons.VALIDATION_FAILED, env.Emt.Errors.Submit(ReportFilterEnvironment.Anna, Guid.NewGuid(), TestEnvironment.Hall1, Guid.Empty, "x").Reason, "an invalid report stays invalid");
        Assert.AreEqual(1, env.Emt.Index.Count, "nothing was created");

        // handling errors is not affected
        Assert.IsTrue(env.Emt.Errors.GetDetail(ReportFilterEnvironment.Lars, existing.Id).Successful);
        Assert.IsTrue(env.Emt.Errors.Resolve(ReportFilterEnvironment.Lars, existing.Id, existing.Version, null).Successful);
    }

    [TestMethod]
    public void UT_WRF_16_Workstations_without_users_limit_nobody_and_two_sessions_of_a_user_get_the_same_codes()
    {
        var env = new ReportFilterEnvironment();
        var wsA = env.CreateWorkstation("WS-A", null, env.Scan, env.Prn);
        _ = env.CreateWorkstation("WS-B", null, env.Net);

        foreach (var user in new[] { ReportFilterEnvironment.Anna, ReportFilterEnvironment.Ben, ReportFilterEnvironment.Chris })
        {
            AssertLikeBefore(env, user);
        }

        _ = env.UpdateWorkstation(wsA, new WorkstationInput { CurrentUserSent = true, CurrentUserId = ReportFilterEnvironment.Anna });
        var first = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.FormRequest());
        var second = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.FormRequest());
        Assert.IsTrue(JToken.DeepEquals(first["ErrorCodes"], second["ErrorCodes"]));
        Assert.AreEqual(3, ((JArray)first["ErrorCodes"]!).Count, "two codes and \"other\"");
    }

    [TestMethod]
    public void UT_WRF_17_The_form_stays_fast_with_200_workstations_1000_codes_and_50_users()
    {
        var env = new ReportFilterEnvironment();
        var codeIds = new List<Guid>();
        for (var i = 0; i < 1000; i++)
        {
            var code = new ErrorCode { Id = Guid.NewGuid(), Code = $"C-{i:0000}", Title = $"Code {i}", Group = "General", DefaultSeverity = Severity.Warning, Active = true, Version = 1 };
            env.Emt.CatalogStorage.Codes[code.Id] = code;
            codeIds.Add(code.Id);
        }

        var users = Enumerable.Range(0, 50).Select(i => Guid.Parse($"d0000000-0000-0000-0000-{i:000000000000}")).ToList();
        for (var i = 0; i < 200; i++)
        {
            Guid? user = i < users.Count ? users[i] : null;
            _ = env.Seed($"WS-{i:000}", user, true, [.. codeIds.Skip(i * 5 % 980).Take(20)]);
        }

        foreach (var user in users)
        {
            env.Emt.Source.Grant(Constants.Permissions.REPORT_ERRORS, user);
        }

        env.Emt.Build();
        env.Wire();

        var slowest = TimeSpan.Zero;
        foreach (var user in users)
        {
            var stopwatch = Stopwatch.StartNew();
            var form = env.Form(user);
            stopwatch.Stop();
            Assert.AreEqual(Constants.Limits.MAX_REPORT_CODES + 1, form.Codes.Count, "the first codes by code and \"other\"");
            Assert.IsTrue(form.WorkstationScoped);
            slowest = stopwatch.Elapsed > slowest ? stopwatch.Elapsed : slowest;
        }

        Assert.IsTrue(slowest < TimeSpan.FromMilliseconds(200), $"slowest form took {slowest.TotalMilliseconds} ms");
    }

    [TestMethod]
    public void UT_WRF_18_A_code_may_be_assigned_to_several_workstations()
    {
        var env = new ReportFilterEnvironment();
        var wsA = env.CreateWorkstation("WS-A", ReportFilterEnvironment.Anna, env.Scan, env.Prn);
        var wsB = env.CreateWorkstation("WS-B", ReportFilterEnvironment.Ben, env.Scan, env.Net);

        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)));
        CollectionAssert.AreEqual(new[] { "NET-03", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Ben)));
        Assert.IsTrue(env.Submit(ReportFilterEnvironment.Anna, env.Scan).Successful);
        Assert.IsTrue(env.Submit(ReportFilterEnvironment.Ben, env.Scan).Successful);

        // adding a code that WS-A has to WS-B is allowed and leaves WS-A as it is
        Assert.IsTrue(env.Index.TryGet(wsA.Id, out var aBefore));
        _ = env.SetCodes(wsB, env.Scan, env.Net, env.Prn);
        Assert.IsTrue(env.Index.TryGet(wsA.Id, out var aAfter));
        Assert.AreEqual(aBefore.Version, aAfter.Version);
        CollectionAssert.AreEqual(aBefore.ErrorCodeIds, aAfter.ErrorCodeIds);
        CollectionAssert.AreEqual(new[] { "NET-03", "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Ben)));
        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Anna)));
    }

    /// <summary>
    /// UT-PRP-02 (FEATURE-2026-007, AC-18): the codes a template gives its workstations are the codes their users report from; when the
    /// template changes its codes, the report page follows at once through the existing scope of FEATURE-2026-003.
    /// </summary>
    [TestMethod]
    public void UT_PRP_02_After_a_template_changed_its_codes_the_user_of_a_workstation_using_it_reports_from_the_new_ones()
    {
        var env = new ReportFilterEnvironment();
        var template = env.Workstations.CreateTemplate(ReportFilterEnvironment.Mia, "t1", "Đóng gói", [env.Scan, env.Prn]).Value!.Template;
        foreach (var (code, user) in new[] { ("WS-A", ReportFilterEnvironment.Anna), ("WS-B", ReportFilterEnvironment.Ben) })
        {
            var created = env.Workstations.Create(ReportFilterEnvironment.Mia, code, new WorkstationInput { Code = code, TemplateSent = true, TemplateId = template.Id, CurrentUserSent = true, CurrentUserId = user });
            Assert.IsTrue(created.Successful, created.Reason);
        }

        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Ben)));

        Assert.IsTrue(env.Workstations.UpdateTemplate(ReportFilterEnvironment.Mia, template.Id, null, [env.Scan, env.Net]).Successful);

        CollectionAssert.AreEqual(new[] { "NET-03", "SCAN-01" }, ReportFilterEnvironment.CodesOf(env.Form(ReportFilterEnvironment.Ben)));
        Assert.IsTrue(env.Form(ReportFilterEnvironment.Ben).WorkstationScoped);
        Assert.AreEqual(Reasons.ERROR_CODE_NOT_ASSIGNED, env.Submit(ReportFilterEnvironment.Ben, env.Prn).Reason, "the code the template dropped");
        Assert.IsTrue(env.Submit(ReportFilterEnvironment.Ben, env.Net).Successful, "the code the template added");
    }
}
