using FSDEV.MOD.Emt.Emt.Domain;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>FEATURE-2026-008 (1.9): the severities are the three levels of the notification types of Horizon; "Critical" of older data is an error.</summary>
[TestClass]
public class SeverityTests
{
    [TestMethod]
    public void UT_SEV_01_There_are_three_severities_and_Critical_is_read_as_Error()
    {
        CollectionAssert.AreEqual(new[] { Severity.Info, Severity.Warning, Severity.Error }, Enum.GetValues<Severity>());
        Assert.IsTrue(ErrorEnumExtensions.TryParseSeverity("Critical", out var legacy));
        Assert.AreEqual(Severity.Error, legacy);
        Assert.AreEqual("Error", legacy.ToWire(), "written back as Error");
    }

    [TestMethod]
    public void UT_SEV_02_An_error_code_saved_with_Critical_gets_Error()
    {
        var env = new TestEnvironment();
        var code = env.Catalog.GetAll().Single(c => c.Code == "SCAN-01");

        var saved = env.Admin.SaveCode(TestEnvironment.Fay, code.Id, code.Version, code.Code, code.Title, code.Description, code.Instructions, code.Group, "Critical", true);

        Assert.IsTrue(saved.Successful, saved.Reason);
        Assert.IsTrue(env.Catalog.TryGet(code.Id, out var stored));
        Assert.AreEqual(Severity.Error, stored.DefaultSeverity);
    }

    [TestMethod]
    public void UT_SEV_03_A_reported_error_takes_the_severity_of_its_code()
    {
        var env = new TestEnvironment();
        var code = env.Catalog.GetAll().Single(c => c.Code == "SCAN-01");
        Assert.IsTrue(env.Admin.SaveCode(TestEnvironment.Fay, code.Id, code.Version, code.Code, code.Title, code.Description, code.Instructions, code.Group, "Info", true).Successful);

        var error = env.Submit(codeId: code.Id);

        Assert.AreEqual(Severity.Info, error.Severity);
    }
}
