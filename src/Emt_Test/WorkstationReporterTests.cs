using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using FSDEV.MOD.Emt.Emt_Server.Tables;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// The reporter takes the workstation he is assigned to (FEATURE-2026-006, AC-01…AC-12 of 01-ba-design): the report form, the report, the stored
/// error, the error list column and the notification text. The workstation is always read from the assignment of the user, never from a request.
/// </summary>
[TestClass]
public class WorkstationReporterTests
{
    private const string MIDDLE_DOT = "·";

    private static ReportFilterEnvironment CreateEnv(out WorkstationRecord wsA)
    {
        var env = new ReportFilterEnvironment();
        wsA = env.CreateWorkstation("WS-A", ReportFilterEnvironment.Anna, env.Scan, env.Prn);
        wsA = env.UpdateWorkstation(wsA, new WorkstationInput { Name = "Packing 1", Position = WorkstationTestEnvironment.Hall2Og, PositionSent = true });
        return env;
    }

    // ---- scope (B1) ----

    [TestMethod]
    public void UT_WSR_01_The_scope_has_the_workstation_of_the_user_with_the_place_text_of_the_table_labels()
    {
        var env = CreateEnv(out var wsA);

        var scope = new WorkstationReportScope(env.Index, WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson())).GetFor(ReportFilterEnvironment.Anna);

        Assert.AreEqual(ReportScopeKind.Assigned, scope.Kind);
        Assert.IsNotNull(scope.Workstation);
        Assert.AreEqual(wsA.Id, scope.Workstation.Id);
        Assert.AreEqual("WS-A", scope.Workstation.Code);
        Assert.AreEqual("Packing 1", scope.Workstation.Name);
        Assert.AreEqual("Hall 2 / OG", scope.Workstation.PlaceText, "the labels of the Hall/Floor column");
    }

    [TestMethod]
    public void UT_WSR_02_Without_labels_the_place_text_falls_back_to_the_names_of_the_drawing_and_is_empty_without_position()
    {
        var env = CreateEnv(out _);
        var noLabels = new WorkstationReportScope(env.Index, WorkstationConfig.Disabled);

        Assert.AreEqual("Halle102 / 70–99", noLabels.GetFor(ReportFilterEnvironment.Anna).Workstation!.PlaceText, "Hall and FloorRange of the position");
        Assert.AreEqual("Halle102 / 70–99", new WorkstationReportScope(env.Index).GetFor(ReportFilterEnvironment.Anna).Workstation!.PlaceText, "no config at all");

        _ = env.CreateWorkstation("WS-NOPOS", ReportFilterEnvironment.Ben, env.Net);
        Assert.AreEqual(string.Empty, noLabels.GetFor(ReportFilterEnvironment.Ben).Workstation!.PlaceText, "not placed on the drawing");
    }

    [TestMethod]
    public void UT_WSR_03_No_workstation_or_an_inactive_one_gives_no_workstation_in_the_scope()
    {
        var env = CreateEnv(out var wsA);
        var scope = new WorkstationReportScope(env.Index, WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson()));

        Assert.AreEqual(ReportScopeKind.All, scope.GetFor(ReportFilterEnvironment.Chris).Kind);
        Assert.IsNull(scope.GetFor(ReportFilterEnvironment.Chris).Workstation);

        _ = env.UpdateWorkstation(wsA, new WorkstationInput { Active = false });
        Assert.AreEqual(ReportScopeKind.All, scope.GetFor(ReportFilterEnvironment.Anna).Kind, "BR-01: not active = none");
        Assert.IsNull(scope.GetFor(ReportFilterEnvironment.Anna).Workstation);
        Assert.IsFalse(env.Index.TryGetAssignedTo(ReportFilterEnvironment.Anna, out _));
    }

    [TestMethod]
    public void UT_WSR_04_Data_with_several_workstations_per_user_takes_the_first_by_code_and_the_union_of_the_codes()
    {
        var env = new ReportFilterEnvironment();
        // written before BR-02 of FEATURE-2026-003: the index is filled without the check of the service
        var second = new WorkstationRecord { Id = Guid.NewGuid(), Code = "WS-02", CodeKey = "WS-02", Name = "Second", Active = true, CurrentUserId = ReportFilterEnvironment.Anna, ErrorCodeIds = [env.Prn] };
        var first = new WorkstationRecord { Id = Guid.NewGuid(), Code = "WS-01", CodeKey = "WS-01", Name = "First", Active = true, CurrentUserId = ReportFilterEnvironment.Anna, ErrorCodeIds = [env.Scan] };
        var index = new WorkstationIndex();
        index.Load([second, first]);

        var scope = new WorkstationReportScope(index).GetFor(ReportFilterEnvironment.Anna);

        Assert.AreEqual(first.Id, scope.Workstation!.Id, "AC-11: the first by code");
        CollectionAssert.AreEquivalent(new[] { env.Scan, env.Prn }, scope.CodeIds.ToArray(), "the grid stays the union of the codes");
    }

    // ---- report form (B2) ----

    [TestMethod]
    public void UT_WSR_05_The_form_of_a_user_at_a_workstation_has_no_location_and_does_not_read_the_structure()
    {
        var env = CreateEnv(out var wsA);
        var calls = env.Emt.LocationSource.Calls;

        var form = env.Form(ReportFilterEnvironment.Anna);

        Assert.IsFalse(form.LocationEnabled, "AC-01");
        Assert.AreEqual(0, form.Locations.Count);
        Assert.AreEqual(calls, env.Emt.LocationSource.Calls, "the locations are not read");
        Assert.AreEqual(wsA.Id, form.Workstation!.Id);
        CollectionAssert.AreEqual(new[] { "PRN-02", "SCAN-01" }, ReportFilterEnvironment.CodesOf(form));
    }

    [TestMethod]
    public void UT_WSR_06_The_form_of_a_user_at_no_workstation_has_no_locations_either()
    {
        var env = CreateEnv(out _);

        var form = env.Form(ReportFilterEnvironment.Chris);

        Assert.IsNull(form.Workstation, "AC-03");
        // FEATURE-2026-007 (OQ-A8, FR-A6): scope All, the form asks no location
        Assert.IsFalse(form.LocationEnabled);
        Assert.AreEqual(0, form.Locations.Count);
    }

    [TestMethod]
    public void UT_WSR_06b_A_user_at_no_workstation_reports_without_a_location_id_while_the_location_switch_is_on()
    {
        var env = CreateEnv(out _);
        var calls = env.Emt.LocationSource.Calls;

        var result = env.Emt.Errors.Submit(ReportFilterEnvironment.Chris, Guid.NewGuid(), null, env.Scan, "x");

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.IsNull(result.Value!.Error.WorkstationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationPath);
        Assert.AreEqual(calls, env.Emt.LocationSource.Calls, "the structure is not read");
    }

    [TestMethod]
    public void UT_WSR_07_The_reply_of_the_form_has_the_workstation_block_or_null()
    {
        var env = CreateEnv(out var wsA);

        var anna = env.Send(ReportFilterEnvironment.Anna, ReportFilterEnvironment.FormRequest());
        Assert.IsTrue(anna["Successful"]!.Value<bool>());
        var block = (JObject)anna["Workstation"]!;
        Assert.AreEqual(wsA.Id.ToString(), block["WorkstationId"]!.Value<string>());
        Assert.AreEqual("WS-A", block["Code"]!.Value<string>());
        Assert.AreEqual("Packing 1", block["Name"]!.Value<string>());
        Assert.AreEqual("Hall 2 / OG", block["PlaceText"]!.Value<string>());
        Assert.IsFalse(anna["LocationEnabled"]!.Value<bool>());
        Assert.AreEqual(0, ((JArray)anna["Locations"]!).Count);

        var chris = env.Send(ReportFilterEnvironment.Chris, ReportFilterEnvironment.FormRequest());
        Assert.AreEqual(JTokenType.Null, chris["Workstation"]!.Type, "the key is always sent");
        Assert.IsFalse(chris["LocationEnabled"]!.Value<bool>());
        Assert.AreEqual(0, ((JArray)chris["Locations"]!).Count);
    }

    // ---- report (B3) ----

    [TestMethod]
    public void UT_WSR_08_A_report_takes_the_workstation_and_ignores_the_location_id_of_the_request()
    {
        var env = CreateEnv(out var wsA);
        var calls = env.Emt.LocationSource.Calls;

        // the request still carries a LocationId (Submit of the environment sends Hall1): it is ignored
        var result = env.Submit(ReportFilterEnvironment.Anna, env.Scan);

        Assert.IsTrue(result.Successful, result.Reason);
        var error = result.Value!.Error;
        Assert.AreEqual(wsA.Id, error.WorkstationId);
        Assert.AreEqual("WS-A", error.WorkstationCode);
        Assert.AreEqual("Packing 1", error.WorkstationName);
        Assert.AreEqual(string.Empty, error.LocationId, "BR-04");
        Assert.AreEqual("Hall 2 / OG", error.LocationPath, "AC-02: the place text of the workstation");
        Assert.AreEqual(calls, env.Emt.LocationSource.Calls, "the structure is not read");
        Assert.IsTrue(env.Emt.Store.Records.TryGetValue(error.Id, out var stored));
        Assert.AreEqual(wsA.Id, stored.WorkstationId, "written to the store");
    }

    [TestMethod]
    public void UT_WSR_09_A_report_needs_no_location_id_at_a_workstation_and_the_other_checks_stay()
    {
        var env = CreateEnv(out _);

        var ok = env.Emt.Errors.Submit(ReportFilterEnvironment.Anna, Guid.NewGuid(), null, env.Scan, "x");
        Assert.IsTrue(ok.Successful, ok.Reason);

        var rejected = env.Emt.Errors.Submit(ReportFilterEnvironment.Anna, Guid.NewGuid(), null, env.Hall, "x");
        Assert.AreEqual(Reasons.ERROR_CODE_NOT_ASSIGNED, rejected.Reason, "the codes of the workstation still count");
    }

    [TestMethod]
    public void UT_WSR_10_A_workstation_removed_between_form_and_report_gives_an_error_without_workstation_and_without_location()
    {
        var env = CreateEnv(out var wsA);
        Assert.IsNotNull(env.Form(ReportFilterEnvironment.Anna).Workstation);
        _ = env.UpdateWorkstation(wsA, new WorkstationInput { CurrentUserSent = true, CurrentUserId = null });

        var result = env.Emt.Errors.Submit(ReportFilterEnvironment.Anna, Guid.NewGuid(), null, env.Scan, "x");

        // FEATURE-2026-007 (OQ-A8): no LocationId is needed any more, the user is in scope All now
        Assert.IsTrue(result.Successful, result.Reason);
        Assert.IsNull(result.Value!.Error.WorkstationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationPath);
        Assert.AreEqual(1, env.Emt.Index.Count);

        // a LocationId that is still sent and valid is used
        var again = env.Submit(ReportFilterEnvironment.Anna, env.Scan);
        Assert.IsTrue(again.Successful, again.Reason);
        Assert.IsNull(again.Value!.Error.WorkstationId);
        Assert.AreEqual(TestEnvironment.Hall1, again.Value.Error.LocationId);
        Assert.AreEqual("Hall 1 / Wareneingang", again.Value.Error.LocationPath);
    }

    [TestMethod]
    public void UT_WSR_11_A_user_moved_to_another_workstation_reports_from_the_workstation_at_the_time_of_the_report()
    {
        var env = CreateEnv(out var wsA);
        var wsB = env.CreateWorkstation("WS-B", null, env.Scan);
        wsB = env.UpdateWorkstation(wsB, new WorkstationInput { Name = "Packing 2" });
        Assert.IsNotNull(env.Form(ReportFilterEnvironment.Anna).Workstation);
        _ = env.UpdateWorkstation(wsA, new WorkstationInput { CurrentUserSent = true, CurrentUserId = null });
        _ = env.UpdateWorkstation(wsB, new WorkstationInput { CurrentUserSent = true, CurrentUserId = ReportFilterEnvironment.Anna });

        var result = env.Submit(ReportFilterEnvironment.Anna, env.Scan);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(wsB.Id, result.Value!.Error.WorkstationId, "AC-06");
        Assert.AreEqual("WS-B", result.Value.Error.WorkstationCode);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationPath, "WS-B is not placed on the drawing");
    }

    [TestMethod]
    public void UT_WSR_12_The_workstation_of_an_error_is_a_snapshot_of_the_time_of_the_report()
    {
        var env = CreateEnv(out var wsA);
        var error = env.Submit(ReportFilterEnvironment.Anna, env.Scan).Value!.Error;

        _ = env.UpdateWorkstation(wsA, new WorkstationInput { Name = "Packing A" });
        Assert.IsTrue(env.Workstations.Delete(ReportFilterEnvironment.Mia, wsA.Id).Successful);

        Assert.IsTrue(env.Emt.Errors.TryGet(error.Id, out var stored));
        Assert.AreEqual("Packing 1", stored.WorkstationName, "AC-07 / BR-03");
        Assert.AreEqual("WS-A", stored.WorkstationCode);
        Assert.AreEqual(wsA.Id, stored.WorkstationId);
    }

    [TestMethod]
    public void UT_WSR_13_A_workstation_id_in_the_request_is_ignored()
    {
        var env = CreateEnv(out var wsA);
        var request = ReportFilterEnvironment.SubmitRequest(env.Scan);
        request["WorkstationId"] = Guid.NewGuid().ToString();
        request["WorkstationCode"] = "FAKE";

        var reply = env.Send(ReportFilterEnvironment.Anna, request);

        Assert.IsTrue(reply["Successful"]!.Value<bool>());
        var error = env.Emt.Index.GetAll().Single();
        Assert.AreEqual(wsA.Id, error.WorkstationId, "AC-10");
        Assert.AreEqual("WS-A", error.WorkstationCode);
    }

    [TestMethod]
    public void UT_WSR_14_Without_the_location_switch_a_report_at_a_workstation_still_has_the_workstation()
    {
        var env = CreateEnv(out var wsA);
        var withoutLocation = new ErrorService(env.Emt.Store, env.Emt.Index, env.Emt.Sequence, env.Emt.Catalog, env.Emt.Locations, env.Emt.Permissions, env.Emt.Clock, locationEnabled: false);
        withoutLocation.UseReportCodeScope(new WorkstationReportScope(env.Index, WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson())));

        var result = withoutLocation.Submit(ReportFilterEnvironment.Anna, Guid.NewGuid(), null, env.Scan, "x");

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(wsA.Id, result.Value!.Error.WorkstationId);
        Assert.AreEqual("Hall 2 / OG", result.Value.Error.LocationPath);
    }

    // ---- storage and JSON (B4, B5) ----

    private static ErrorRecord CreateRecord(Guid? workstationId) => new()
    {
        Id = Guid.NewGuid(),
        Number = 7,
        ErrorNumber = "EMT-000007",
        ClientRequestId = Guid.NewGuid(),
        Status = ErrorStatus.New,
        Severity = Severity.Warning,
        ErrorCodeId = Guid.NewGuid(),
        ErrorCode = "SCAN-01",
        CodeTitle = "Scanner",
        LocationId = string.Empty,
        LocationPath = "Hall 2 / OG",
        WorkstationId = workstationId,
        WorkstationCode = workstationId is null ? string.Empty : "WS-01",
        WorkstationName = workstationId is null ? string.Empty : "Packing 1",
        Description = "d",
        ReporterUserId = Guid.NewGuid(),
        ReporterName = "anna",
        ReportedAt = 1_763_900_000_000,
        LastChangedAt = 1_763_900_000_000,
        LastChangedByName = "anna",
        Version = 1,
    };

    [TestMethod]
    public void UT_WSR_15_The_workstation_survives_a_round_trip_through_the_ilp_schema_and_a_clone()
    {
        var record = CreateRecord(Guid.NewGuid());

        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(ErrorRecordIlpMapper.ToIlpState(record), out var parsed));

        Assert.AreEqual(record.WorkstationId, parsed.WorkstationId);
        Assert.AreEqual("WS-01", parsed.WorkstationCode);
        Assert.AreEqual("Packing 1", parsed.WorkstationName);
        var clone = record.Clone();
        Assert.AreEqual(record.WorkstationId, clone.WorkstationId);
        Assert.AreEqual("WS-01", clone.WorkstationCode);
        Assert.AreEqual("Packing 1", clone.WorkstationName);

        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(ErrorRecordIlpMapper.ToIlpState(CreateRecord(null)), out var without));
        Assert.IsNull(without.WorkstationId);
        Assert.AreEqual(string.Empty, without.WorkstationCode);
    }

    [TestMethod]
    public void UT_WSR_16_An_error_saved_before_the_feature_has_no_workstation_keys_and_reads_as_empty()
    {
        var state = ErrorRecordIlpMapper.ToIlpState(CreateRecord(Guid.NewGuid()));
        Assert.IsTrue(state.Remove(new StringState("WorkstationId"), out _));
        Assert.IsTrue(state.Remove(new StringState("WorkstationCode"), out _));
        Assert.IsTrue(state.Remove(new StringState("WorkstationName"), out _));

        Assert.IsTrue(ErrorRecordIlpMapper.TryParse(state, out var parsed), "AC-12");

        Assert.IsNull(parsed.WorkstationId);
        Assert.AreEqual(string.Empty, parsed.WorkstationCode);
        Assert.AreEqual(string.Empty, parsed.WorkstationName);
        var json = parsed.ToSummaryJson();
        Assert.AreEqual(string.Empty, json["WorkstationId"]!.Value<string>());
        Assert.AreEqual("Hall 2 / OG", MyErrorsTables.ToRow(parsed)[MyErrorsTables.WORKSTATION], "an old error shows its place");
    }

    [TestMethod]
    public void UT_WSR_17_The_summary_json_has_the_workstation_fields()
    {
        var id = Guid.NewGuid();

        var json = CreateRecord(id).ToSummaryJson(true);

        Assert.AreEqual(id.ToString(), json["WorkstationId"]!.Value<string>());
        Assert.AreEqual("WS-01", json["WorkstationCode"]!.Value<string>());
        Assert.AreEqual("Packing 1", json["WorkstationName"]!.Value<string>());
        var none = CreateRecord(null).ToSummaryJson();
        Assert.AreEqual(JTokenType.String, none["WorkstationId"]!.Type);
        Assert.AreEqual(string.Empty, none["WorkstationId"]!.Value<string>());
        Assert.AreEqual(string.Empty, none["WorkstationCode"]!.Value<string>());
        Assert.AreEqual(string.Empty, none["WorkstationName"]!.Value<string>());
    }

    [TestMethod]
    public void UT_WSR_18_The_error_list_workstation_column_shows_the_name_else_the_code_else_the_place()
    {
        Assert.IsTrue(MyErrorsTables.GetColumns().Any(column => column.Name == "Workstation"));

        Assert.AreEqual("Packing 1", MyErrorsTables.ToRow(CreateRecord(Guid.NewGuid()))["Workstation"], "AC-02 (one column, the name)");
        var noName = CreateRecord(Guid.NewGuid());
        noName.WorkstationName = string.Empty;
        Assert.AreEqual("WS-01", MyErrorsTables.ToRow(noName)["Workstation"], "just the code without a name");
        Assert.AreEqual("Hall 2 / OG", MyErrorsTables.ToRow(CreateRecord(null))["Workstation"], "AC-03: without workstation the place");
        var nothing = CreateRecord(null);
        nothing.LocationPath = string.Empty;
        Assert.AreEqual("-", MyErrorsTables.ToRow(nothing)["Workstation"], "the dash of the other columns");
    }

    // ---- notification (B6) ----

    [TestMethod]
    public void UT_WSR_19_The_notification_location_text_names_the_workstation()
    {
        var withPlace = CreateRecord(Guid.NewGuid());
        Assert.AreEqual($"WS-01 {MIDDLE_DOT} Packing 1 {MIDDLE_DOT} Hall 2 / OG", IlpNotificationPublisher.GetLocationText(withPlace), "AC-09");

        var noPlace = CreateRecord(Guid.NewGuid());
        noPlace.LocationPath = string.Empty;
        Assert.AreEqual($"WS-01 {MIDDLE_DOT} Packing 1", IlpNotificationPublisher.GetLocationText(noPlace));

        var noWorkstation = CreateRecord(null);
        noWorkstation.LocationPath = "Hall 1 / Wareneingang";
        Assert.AreEqual("Hall 1 / Wareneingang", IlpNotificationPublisher.GetLocationText(noWorkstation), "unchanged without workstation");
        noWorkstation.LocationPath = string.Empty;
        Assert.AreEqual("-", IlpNotificationPublisher.GetLocationText(noWorkstation));
    }
}
