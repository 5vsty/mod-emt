using FSDEV.Common.Translations;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Workstations;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using T = FSDEV.MOD.Emt.Emt_Server.Workstations.WorkstationListTable;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationTableTests
{
    [TestMethod]
    public void UT_TBL_01_A_row_has_exactly_the_columns_of_the_contract_and_the_labels_of_the_config()
    {
        var env = new Env();
        var placed = env.Create("WS-PICK-01", "Picking 1", Env.Hall2Og, typeId: "PICKING");
        var unplaced = env.Create("WS-QC-03", "QC 3");

        var columns = T.GetColumns().Select(column => column.Name).ToList();
        CollectionAssert.AreEquivalent(new[] { "Code", "Name", "TypeId", "HallFloor", "Hall", "Placed", "Status", "Active", "PosHall", "PosFloor", "PosX", "PosY", "PosZ", "Version" }, columns, "07 §4");
        Assert.IsTrue(T.GetColumns().All(column => !column.UseForCsv), "no CSV export (BR-24)");

        var row = T.ToRow(placed, env.Config);
        CollectionAssert.AreEquivalent(columns, row.Keys.ToList());
        Assert.AreEqual("WS-PICK-01", row["Code"]);
        Assert.AreEqual("Picking 1", row["Name"]);
        Assert.AreEqual("PICKING", row["TypeId"]);
        Assert.AreEqual("Hall 2 / OG", row["HallFloor"]);
        Assert.AreEqual("Hall 2", row["Hall"]);
        Assert.AreEqual("True", row["Placed"], "string, so the AMF multiselect filter matches");
        Assert.AreEqual("Running", row["Status"]);
        Assert.AreEqual("True", row["Active"]);
        Assert.AreEqual("Halle102", row["PosHall"]);
        Assert.AreEqual(1, row["PosFloor"]);
        Assert.AreEqual(1520.5, row["PosX"]);
        Assert.AreEqual(-830d, row["PosY"]);
        Assert.AreEqual(70, row["PosZ"]);
        Assert.AreEqual(1L, row["Version"]);

        var empty = T.ToRow(unplaced, env.Config);
        Assert.AreEqual(string.Empty, empty["HallFloor"]);
        Assert.AreEqual(string.Empty, empty["Hall"]);
        Assert.AreEqual("False", empty["Placed"]);
        Assert.AreEqual("False", T.ToRow(env.Service.Update(Env.Mgr1, "u1", unplaced.Id, 1, new WorkstationInput { Active = false }).Value!, env.Config)["Active"]);
        Assert.AreEqual(string.Empty, empty["PosHall"]);
    }

    [TestMethod]
    public void UT_TBL_02_Code_and_name_are_searchable_and_nothing_refers_to_the_structure()
    {
        var columns = T.GetColumns();

        CollectionAssert.AreEquivalent(new[] { "Code", "Name" }, columns.Where(column => !column.ExcludeFromFullTextSearch).Select(column => column.Name).ToArray());
        Assert.IsFalse(columns.Any(column => column.Name.Contains("Location", StringComparison.OrdinalIgnoreCase)), "no structure column");
        Assert.IsTrue(columns.All(column => !column.Translate));
    }

    [TestMethod]
    public void UT_TBL_03_Rows_follow_create_update_and_delete()
    {
        var env = new Env();
        var table = new T(env.Config);
        Assert.IsTrue(table.Initialize(new FakeFesClient(), new Translations("none"), 1000));
        env.Service.AddObserver(table);

        var created = env.Create("WS-PICK-01");
        Assert.IsTrue(table.ContainsRow(created.Id), "created");

        Assert.IsTrue(env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { Position = Env.Hall1Eg, PositionSent = true }).Successful);
        Assert.IsTrue(table.ContainsRow(created.Id), "updated, not removed");

        Assert.IsTrue(env.Service.Delete(Env.Mgr1, created.Id).Successful);
        Assert.IsFalse(table.ContainsRow(created.Id), "deleted");

        var other = env.Create("WS-PICK-02");
        table.Load(env.Index.GetAll());
        Assert.IsTrue(table.ContainsRow(other.Id), "loading again is possible");
    }
}
