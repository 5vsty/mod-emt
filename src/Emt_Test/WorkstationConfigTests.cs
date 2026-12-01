using FSDEV.Common.Translations;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.ModuleConfig;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationConfigTests
{
    private static JObject DefaultConfig() => JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ModuleConfig", "defaultModuleConfig.json")));

    private static string RepositoryFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Emt.sln")))
        {
            directory = directory.Parent;
        }

        Assert.IsNotNull(directory, "Emt.sln not found above the test output");
        return Path.Combine([directory.FullName, .. parts]);
    }

    private static JObject IlpConfig(JObject? workstation = null)
    {
        var config = new JObject { ["ModuleVersion"] = "1.0.0", ["ModuleInstanceName"] = "Emt", ["Active"] = true };
        if (workstation is not null)
        {
            config["Workstation"] = workstation;
        }

        return config;
    }

    [TestMethod]
    public void UT_CFG_01_The_default_module_config_has_the_block_disabled()
    {
        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(), DefaultConfig(), out var moduleConfig));

        var config = WorkstationConfig.TryParse(moduleConfig.JsonRepresentation);

        Assert.IsFalse(config.Enabled);
        Assert.AreEqual(6, config.Types.Count);
        Assert.IsTrue(moduleConfig.JsonRepresentation["Workstation"] is JObject, "the block goes to the frontend with LoadModule");
        Assert.IsTrue(moduleConfig.LocationEnabled, "the EMT location switch is not touched");
    }

    [TestMethod]
    public void UT_CFG_01_A_missing_or_broken_block_means_disabled()
    {
        Assert.IsFalse(WorkstationConfig.TryParse(new JObject()).Enabled);
        Assert.IsFalse(WorkstationConfig.TryParse(null).Enabled);
        Assert.IsFalse(WorkstationConfig.TryParse(new JObject { ["Workstation"] = "yes" }).Enabled);
        Assert.IsFalse(WorkstationConfig.TryParse(new JObject { ["Workstation"] = new JObject { ["Enabled"] = "true" } }).Enabled);
        Assert.IsTrue(WorkstationConfig.TryParse(new JObject { ["Workstation"] = new JObject { ["Enabled"] = true } }).Enabled);
    }

    [TestMethod]
    public void UT_CFG_01_Disabled_workstations_register_nothing_and_create_no_ilp_state()
    {
        var ilp = new FakeIlp();
        var fes = new FakeFesClient();
        var permissions = new EmtPermissionService(new FakePermissionSource());

        var module = WorkstationModule.Build(ilp, fes, permissions, WorkstationTestEnvironment.ConfigJson(enabled: false), 1000, new Translations("none"), new FakeClock());

        Assert.IsNull(module);
        Assert.AreEqual(0, ilp.Sent.Count, "no root on ILP");
        Assert.AreEqual(0, fes.MessageHandlers.Count, "no table");

        Assert.IsNull(WorkstationModule.Build(ilp, fes, permissions, new JObject(), 1000, new Translations("none"), new FakeClock()), "missing block");
    }

    [TestMethod]
    public void UT_CFG_02_Types_and_labels_are_read_and_arrays_from_ilp_replace_the_defaults()
    {
        var workstation = JObject.Parse("""
            { "Enabled": true,
              "Types": [ { "Id": "A", "Name": { "de": "Aa", "en": "Ab" }, "Icon": "i" }, { "Id": "A" }, { "Name": {} }, { "Id": "B" } ],
              "HallLabels": { "Halle101": "Hall 1", "Broken": 5 },
              "FloorLabels": { "Halle101": { "0": "EG", "1": "OG" }, "Broken": "x" } }
            """);
        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(workstation), DefaultConfig(), out var moduleConfig));

        var config = WorkstationConfig.TryParse(moduleConfig.JsonRepresentation);

        Assert.IsTrue(config.Enabled);
        CollectionAssert.AreEqual(new[] { "A", "B" }, config.Types.Select(type => type.Id).ToArray(), "duplicates and types without id are skipped");
        Assert.AreEqual("Ab", config.Types[0].Name["en"]);
        Assert.AreEqual("i", config.Types[0].Icon);
        Assert.AreEqual(string.Empty, config.Types[1].Icon);
        Assert.AreEqual("Hall 1", config.HallLabels["Halle101"]);
        Assert.IsFalse(config.HallLabels.ContainsKey("Broken"));
        Assert.AreEqual("OG", config.FloorLabels["Halle101"]["1"]);
        Assert.IsFalse(config.FloorLabels.ContainsKey("Broken"));
    }

    [TestMethod]
    public void UT_LBL_01_Labels_come_from_the_config_with_fallback_to_the_drawing_and_the_band()
    {
        var config = WorkstationConfig.TryParse(WorkstationTestEnvironment.ConfigJson());

        Assert.AreEqual("Hall 2", config.GetHallLabel(WorkstationTestEnvironment.Hall2Og));
        Assert.AreEqual("OG", config.GetFloorLabel(WorkstationTestEnvironment.Hall2Og));
        Assert.AreEqual("Hall 2 / OG", config.GetHallFloorLabel(WorkstationTestEnvironment.Hall2Og));

        var unlabeled = new WorkstationPosition(1, 2, 640, "Halle105", 7, "≥ 640");
        Assert.AreEqual("Halle105", config.GetHallLabel(unlabeled));
        Assert.AreEqual("≥ 640", config.GetFloorLabel(unlabeled));
        Assert.AreEqual("Halle105 / ≥ 640", config.GetHallFloorLabel(unlabeled));

        var otherBand = WorkstationTestEnvironment.Hall2Og with { Floor = 2, FloorRange = "100–139" };
        Assert.AreEqual("Hall 2 / 100–139", config.GetHallFloorLabel(otherBand), "a band without label shows its range");

        Assert.AreEqual(string.Empty, config.GetHallLabel(null));
        Assert.AreEqual(string.Empty, config.GetFloorLabel(null));
        Assert.AreEqual(string.Empty, config.GetHallFloorLabel(null));
    }

    [TestMethod]
    public void UT_CFG_03_The_seed_files_contain_the_block_the_scope_and_the_four_permissions()
    {
        var emtConfig = JObject.Parse(File.ReadAllText(RepositoryFile("src", "Emt", "ModuleConfig", "DefaultConfigJson", "emtConfig.json")));
        var block = (JObject)emtConfig[Constants.Ilp.ModuleConfig.MODULE_ID]!["Workstation"]!;
        Assert.IsTrue(block["Enabled"]!.Value<bool>(), "the sample for a site enables the workstations (07 §7)");
        Assert.AreEqual(6, ((JArray)block["Types"]!).Count);

        var permissions = JObject.Parse(File.ReadAllText(RepositoryFile("src", "Emt", "ModuleConfig", "DefaultConfigJson", "permissions.json")));
        CollectionAssert.AreEqual(new[] { Constants.Permissions.SCOPE_ID, WorkstationConstants.Permissions.SCOPE_ID }, ((JArray)permissions["Scope"]!).Select(scope => scope.Value<string>()).ToArray());
        var index = 4;
        foreach (var permission in WorkstationConstants.Permissions.ALL)
        {
            var entry = (JObject)permissions["Permissions"]![permission]!;
            Assert.AreEqual(index++, entry["Index"]!.Value<int>(), permission);
            Assert.IsTrue(entry[WorkstationConstants.Permissions.SCOPE_ID] is JArray, permission);
            Assert.IsNull(entry[Constants.Permissions.SCOPE_ID], $"{permission} is not in the EMT scope");
        }

        foreach (var permission in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            Assert.IsTrue(permissions["Permissions"]![permission]![Constants.Permissions.SCOPE_ID] is JArray, $"{permission} unchanged");
        }
    }

    // ---- isolation and independence of the structure ----

    private static WorkstationModule StartOnFakeIlp(FakeIlp ilp, FakeFesClient fes, EmtPermissionService permissions) =>
        WorkstationModule.Build(ilp, fes, permissions, WorkstationTestEnvironment.ConfigJson(), 1000, new Translations("none"), new FakeClock())!;

    private static void PutRoots(FakeIlp ilp)
    {
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.ROOT));
        ilp.Put(new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.WORKSTATIONS));
    }

    [TestMethod]
    public void UT_STR_01_The_workstations_start_and_work_without_structure_or_project_on_ilp()
    {
        var ilp = new FakeIlp();
        PutRoots(ilp);
        var fes = new FakeFesClient();
        var env = new WorkstationTestEnvironment();

        var module = StartOnFakeIlp(ilp, fes, env.Permissions);

        Assert.IsNotNull(module.Service, "started");
        Assert.IsTrue(module.Handler!.IsAvailable);
        Assert.IsFalse(ilp.States.ContainsKey("Config/structure.json"));
        Assert.IsFalse(ilp.States.ContainsKey("Config/project.json"));
        Assert.IsTrue(fes.MessageHandlers.Count > 0, "the table registered on the authorizing client");

        var created = module.Service!.Create(WorkstationTestEnvironment.Mgr1, "r1", new WorkstationInput { Code = "WS-PICK-01", Name = "Picking", Position = WorkstationTestEnvironment.Hall1Eg, PositionSent = true });
        Assert.IsTrue(created.Successful, created.Reason);
        Assert.IsTrue(module.Table!.ContainsRow(created.Value!.Workstation.Id));
        Assert.IsTrue(module.Service.GetSnapshot(WorkstationTestEnvironment.View1).Successful);
    }

    [TestMethod]
    public void UT_STR_01_The_workstation_code_does_not_use_the_structure()
    {
        var folders = new[] { RepositoryFile("src", "Emt", "Workstations"), RepositoryFile("src", "Emt_Server", "Workstations") };
        foreach (var file in folders.SelectMany(folder => Directory.GetFiles(folder, "*.cs")))
        {
            var code = File.ReadAllText(file);
            foreach (var forbidden in new[] { "IlpParser", "LocationProvider", "structure.json", "project.json" })
            {
                Assert.IsFalse(code.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"{Path.GetFileName(file)} uses {forbidden} (BR-03, AC-67)");
            }
        }
    }

    [TestMethod]
    public void UT_ISO_01_A_failing_start_answers_unavailable_and_does_not_throw()
    {
        var ilp = new FakeIlp();
        ilp.Put(new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.ROOT));
        ilp.Put(new StringState(WorkstationConstants.Paths.WORKSTATIONS, "wrong type"));
        var env = new WorkstationTestEnvironment();

        var module = StartOnFakeIlp(ilp, new FakeFesClient(), env.Permissions);

        Assert.IsNotNull(module);
        Assert.IsNull(module.Service);
        Assert.IsFalse(module.Handler!.IsAvailable);

        var context = WorkstationTestEnvironment.CreateContext(WorkstationTestEnvironment.View1, Guid.NewGuid(), WorkstationTestEnvironment.Request(WorkstationConstants.Requests.GET_SNAPSHOT, "s1"));
        module.Handler.HandleMessage(context);
        var response = (JObject)context.ResponseQueue.Single()[0];
        Assert.IsFalse(response["Successful"]!.Value<bool>());
        Assert.AreEqual(WorkstationConstants.Reasons.UNAVAILABLE, response["Reason"]!.Value<string>());

        context = WorkstationTestEnvironment.CreateContext(WorkstationTestEnvironment.Op1, Guid.NewGuid(), WorkstationTestEnvironment.Request(WorkstationConstants.Requests.GET_SNAPSHOT, "s2"));
        module.Handler.HandleMessage(context);
        Assert.AreEqual(WorkstationConstants.Reasons.FORBIDDEN, ((JObject)context.ResponseQueue.Single()[0])["Reason"]!.Value<string>(), "without permission still Forbidden");
    }

    [TestMethod]
    public void UT_ISO_01_A_rejected_root_creation_makes_the_workstations_unavailable()
    {
        var ilp = new FakeIlp { Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.REJECTED_VALIDATION_FAILED };
        var env = new WorkstationTestEnvironment();

        var module = StartOnFakeIlp(ilp, new FakeFesClient(), env.Permissions);

        Assert.IsFalse(module.Handler!.IsAvailable);
    }
}
