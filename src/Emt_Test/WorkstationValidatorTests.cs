using FSDEV.MOD.Emt.Emt.Workstations;
using Newtonsoft.Json.Linq;
using Keys = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.MessageKeys;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationValidatorTests
{
    private static readonly WorkstationConfig Config = WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson());

    private static WorkstationInput Valid => new() { Code = "WS-PICK-01", Name = "Picking 1", TypeId = "", Status = "Running", Active = true };

    private static List<string> KeysOf(WorkstationInput input, bool validateCode = true) =>
        WorkstationValidator.Validate(input, Config, validateCode).Select(error => error.MessageKey).ToList();

    [TestMethod]
    public void UT_VAL_01_A_code_that_differs_only_in_case_and_spaces_exists_already()
    {
        var env = new WorkstationTestEnvironment();
        env.Create("WS-PICK-01");

        var result = env.Service.Create(WorkstationTestEnvironment.Mgr1, "r2", new WorkstationInput { Code = "ws-pick-01 ", Name = "Picking" });

        Assert.AreEqual(Reasons.CODE_EXISTS, result.Reason);
        Assert.AreEqual(Keys.CODE_EXISTS, result.ValidationErrors.Single().MessageKey);
        Assert.AreEqual("Code", result.ValidationErrors.Single().Field);
        Assert.AreEqual(1, env.Index.Count, "no new workstation");
    }

    [TestMethod]
    public void UT_VAL_02_Only_a_code_gives_exactly_one_error_name_required_and_nothing_about_a_location()
    {
        var errors = WorkstationValidator.Validate(new WorkstationInput { Code = "WS-X-01", Status = "Running" }, Config, true);

        Assert.AreEqual(1, errors.Count);
        Assert.AreEqual("Name", errors[0].Field);
        Assert.AreEqual(Keys.NAME_REQUIRED, errors[0].MessageKey);
    }

    [TestMethod]
    public void UT_VAL_03_The_code_format_is_checked()
    {
        CollectionAssert.AreEqual(new[] { Keys.CODE_FORMAT }, KeysOf(Valid with { Code = "WS PICK/01" }));
        CollectionAssert.AreEqual(new[] { Keys.CODE_FORMAT }, KeysOf(Valid with { Code = new string('A', 21) }));
        CollectionAssert.AreEqual(new[] { Keys.CODE_FORMAT }, KeysOf(Valid with { Code = "WS-PÄCK" }), "no accented letters");
        CollectionAssert.AreEqual(new[] { Keys.CODE_REQUIRED }, KeysOf(Valid with { Code = "   " }));
        CollectionAssert.AreEqual(new[] { Keys.CODE_REQUIRED }, KeysOf(Valid with { Code = null }));
        Assert.AreEqual(0, KeysOf(Valid with { Code = new string('A', 20) }).Count);
        Assert.AreEqual(0, KeysOf(Valid with { Code = " ws_pick-01 " }).Count, "trimmed before the check");
        Assert.AreEqual(0, KeysOf(Valid with { Code = "x x" }, validateCode: false).Count, "the code is not validated on update");
    }

    [TestMethod]
    public void UT_VAL_04_Name_type_and_text_lengths_are_checked()
    {
        CollectionAssert.AreEqual(new[] { Keys.NAME_REQUIRED }, KeysOf(Valid with { Name = "   " }));
        CollectionAssert.AreEqual(new[] { Keys.NAME_TOO_LONG }, KeysOf(Valid with { Name = new string('n', 101) }));
        Assert.AreEqual(0, KeysOf(Valid with { Name = new string('n', 100) }).Count);
        CollectionAssert.AreEqual(new[] { Keys.TYPE_INVALID }, KeysOf(Valid with { TypeId = "UNKNOWN" }));
        Assert.AreEqual(0, KeysOf(Valid with { TypeId = "PICKING" }).Count);
        CollectionAssert.AreEqual(new[] { Keys.DESCRIPTION_TOO_LONG }, KeysOf(Valid with { Description = new string('d', 1001) }));
        CollectionAssert.AreEqual(new[] { Keys.RESPONSIBLE_TOO_LONG }, KeysOf(Valid with { Responsible = new string('r', 101) }));
        CollectionAssert.AreEqual(new[] { Keys.NOTES_TOO_LONG }, KeysOf(Valid with { Notes = new string('n', 2001) }));
        Assert.AreEqual(0, KeysOf(Valid with { Description = new string('d', 1000), Responsible = new string('r', 100), Notes = new string('n', 2000) }).Count);
    }

    [TestMethod]
    public void UT_VAL_05_A_type_the_site_removed_can_be_kept_on_update_but_not_chosen()
    {
        Assert.AreEqual(0, WorkstationValidator.Validate(Valid with { TypeId = "OLD" }, Config, false, unchangedTypeId: "OLD").Count);
        Assert.AreEqual(Keys.TYPE_INVALID, WorkstationValidator.Validate(Valid with { TypeId = "OLD" }, Config, false, unchangedTypeId: "PICKING").Single().MessageKey);
    }

    [TestMethod]
    public void UT_VAL_06_Only_the_three_statuses_are_accepted()
    {
        foreach (var status in new[] { "Running", "Stopped", "Maintenance" })
        {
            Assert.AreEqual(0, KeysOf(Valid with { Status = status }).Count, status);
        }

        foreach (var status in new[] { "running", "Paused", "", "1" })
        {
            CollectionAssert.AreEqual(new[] { Keys.STATUS_INVALID }, KeysOf(Valid with { Status = status }), status);
        }
    }

    [TestMethod]
    public void UT_VAL_07_Create_with_code_and_name_only_succeeds_without_position()
    {
        var env = new WorkstationTestEnvironment();

        var result = env.Service.Create(WorkstationTestEnvironment.Mgr1, "r1", new WorkstationInput { Code = "WS-PICK-11", Name = "Picking 11" });

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(0, result.ValidationErrors.Count);
        Assert.IsNull(result.Value!.Workstation.Position);
    }

    [TestMethod]
    public void UT_VAL_08_Position_ranges_are_checked_but_no_geometry()
    {
        var position = WorkstationTestEnvironment.Hall2Og;
        Assert.AreEqual(0, KeysOf(Valid with { Position = position }).Count);
        Assert.AreEqual(0, KeysOf(Valid with { Position = position with { Hall = "Halle999" } }).Count, "an unknown hall is accepted: the backend has no drawing (05 ADR-004)");
        Assert.AreEqual(0, KeysOf(Valid with { Position = position with { Z = -10000, Floor = 999 } }).Count);

        foreach (var invalid in new[]
        {
            position with { X = double.NaN },
            position with { Y = double.PositiveInfinity },
            position with { Z = 10001 },
            position with { Z = -10001 },
            position with { Hall = "" },
            position with { Hall = new string('h', 101) },
            position with { Floor = -1 },
            position with { Floor = 1000 },
            position with { FloorRange = "" },
            position with { FloorRange = new string('f', 31) },
        })
        {
            CollectionAssert.AreEqual(new[] { Keys.POSITION_INVALID }, KeysOf(Valid with { Position = invalid }), invalid.ToString());
        }

        CollectionAssert.AreEqual(new[] { Keys.POSITION_INVALID }, KeysOf(Valid with { PositionInvalid = true }));
    }

    [TestMethod]
    public void UT_VAL_09_Position_json_is_parsed_by_type()
    {
        Assert.IsTrue(WorkstationPosition.TryParse(null, out var none));
        Assert.IsNull(none);
        Assert.IsTrue(WorkstationPosition.TryParse(JValue.CreateNull(), out none));
        Assert.IsNull(none);

        var json = JObject.Parse("""{ "X": 1520.5, "Y": -830, "Z": 70.0, "Hall": "Halle102", "Floor": 1, "FloorRange": "70–99" }""");
        Assert.IsTrue(WorkstationPosition.TryParse(json, out var parsed));
        Assert.AreEqual(WorkstationTestEnvironment.Hall2Og, parsed);

        foreach (var broken in new[]
        {
            """{ "X": "1", "Y": 0, "Z": 0, "Hall": "H", "Floor": 0, "FloorRange": "r" }""",
            """{ "Y": 0, "Z": 0, "Hall": "H", "Floor": 0, "FloorRange": "r" }""",
            """{ "X": 1, "Y": 0, "Z": 0.5, "Hall": "H", "Floor": 0, "FloorRange": "r" }""",
            """{ "X": 1, "Y": 0, "Z": 0, "Hall": 5, "Floor": 0, "FloorRange": "r" }""",
            """{ "X": 1, "Y": 0, "Z": 0, "Hall": "H", "Floor": 99999999999, "FloorRange": "r" }""",
        })
        {
            Assert.IsFalse(WorkstationPosition.TryParse(JObject.Parse(broken), out _), broken);
        }

        Assert.IsFalse(WorkstationPosition.TryParse(new JArray(), out _));
        Assert.IsFalse(WorkstationPosition.TryParse(new JValue("Halle102"), out _));
    }

    [TestMethod]
    public void UT_VAL_10_Code_normalizer_trims_and_compares_case_insensitively()
    {
        Assert.AreEqual("ws-pick-01", CodeNormalizer.Normalize("  ws-pick-01 "));
        Assert.AreEqual("WS-PICK-01", CodeNormalizer.ToKey(" ws-pick-01 "));
        Assert.AreEqual(CodeNormalizer.ToKey("WS-PICK-01"), CodeNormalizer.ToKey("ws-Pick-01"));
        Assert.AreEqual(string.Empty, CodeNormalizer.Normalize(null));
        Assert.IsTrue(CodeNormalizer.HasValidFormat("A_b-9"));
        Assert.IsFalse(CodeNormalizer.HasValidFormat("A\nB"));
    }

    [TestMethod]
    public void UT_VAL_11_The_create_request_reports_field_errors_through_the_handler()
    {
        var env = new WorkstationTestEnvironment();

        var response = env.SendSingle(WorkstationTestEnvironment.Mgr1, WorkstationTestEnvironment.Request(WorkstationConstants.Requests.CREATE, "r1", ("Code", "WS-X-01")));

        Assert.IsFalse(response["Successful"]!.Value<bool>());
        Assert.AreEqual(Reasons.VALIDATION_FAILED, response["Reason"]!.Value<string>());
        var error = (JObject)((JArray)response["ValidationErrors"]!).Single();
        Assert.AreEqual("Name", error["Field"]!.Value<string>());
        Assert.AreEqual(Keys.NAME_REQUIRED, error["MessageKey"]!.Value<string>());
    }
}
