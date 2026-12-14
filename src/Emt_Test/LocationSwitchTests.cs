using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// Config switch Location.Enabled: false = the facility structure is not read and a report needs no location.
/// Default true keeps the approved behavior (BR-19, FR-08).
/// </summary>
[TestClass]
public class LocationSwitchTests
{
    private static ErrorService WithoutLocation(TestEnvironment env)
        => new(env.Store, env.Index, env.Sequence, env.Catalog, env.Locations, env.Permissions, env.Clock, locationEnabled: false);

    [TestMethod]
    public void Submit_without_location_works_and_never_reads_the_structure_when_the_switch_is_off()
    {
        var env = new TestEnvironment();
        env.LocationSource.Available = false;
        var callsBefore = env.LocationSource.Calls;

        var result = WithoutLocation(env).Submit(TestEnvironment.Anna, Guid.NewGuid(), null, env.ScanCode, "Scanner does not read the code");

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(string.Empty, result.Value!.Error.LocationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationPath);
        Assert.AreEqual(callsBefore, env.LocationSource.Calls, "the structure must not be read");
        Assert.IsTrue(env.Store.Records.ContainsKey(result.Value.Error.Id), "written to the store");
    }

    [TestMethod]
    public void Report_form_data_has_no_locations_and_says_so_when_the_switch_is_off()
    {
        var env = new TestEnvironment();
        env.LocationSource.Available = false;
        var callsBefore = env.LocationSource.Calls;

        var result = WithoutLocation(env).GetReportFormData(TestEnvironment.Anna);

        Assert.IsTrue(result.Successful, result.Reason);
        Assert.IsFalse(result.Value!.LocationEnabled);
        Assert.AreEqual(0, result.Value.Locations.Count);
        Assert.AreEqual(callsBefore, env.LocationSource.Calls);
    }

    [TestMethod]
    public void Location_is_optional_and_the_form_asks_none_also_when_the_switch_is_on()
    {
        // FEATURE-2026-007 (OQ-A8, FR-A6): the operator page sends no location; the workstation feature is off here (no scope), so the user is in scope All
        var env = new TestEnvironment();
        var calls = env.LocationSource.Calls;

        var form = env.Errors.GetReportFormData(TestEnvironment.Anna);
        Assert.IsTrue(form.Successful, form.Reason);
        Assert.IsFalse(form.Value!.LocationEnabled);
        Assert.AreEqual(0, form.Value.Locations.Count);
        Assert.AreEqual(calls, env.LocationSource.Calls, "the structure is not read for the form");

        var result = env.Errors.Submit(TestEnvironment.Anna, Guid.NewGuid(), null, env.ScanCode, "x");
        Assert.IsTrue(result.Successful, result.Reason);
        Assert.AreEqual(string.Empty, result.Value!.Error.LocationId);
        Assert.AreEqual(string.Empty, result.Value.Error.LocationPath);
        Assert.AreEqual(calls, env.LocationSource.Calls, "no LocationId sent: the structure is not read");
    }

    [TestMethod]
    public void A_valid_location_id_that_is_still_sent_is_used_and_an_invalid_or_unreadable_one_is_ignored()
    {
        var env = new TestEnvironment();

        var valid = env.Errors.Submit(TestEnvironment.Anna, Guid.NewGuid(), TestEnvironment.Hall2, env.ScanCode, "x");
        Assert.AreEqual("Hall 2 / Versand", valid.Value!.Error.LocationPath);

        var invalid = env.Errors.Submit(TestEnvironment.Anna, Guid.NewGuid(), Guid.NewGuid().ToString(), env.ScanCode, "x");
        Assert.IsTrue(invalid.Successful, invalid.Reason);
        Assert.AreEqual(string.Empty, invalid.Value!.Error.LocationPath);

        env.LocationSource.Available = false;
        env.Build();
        var unreadable = env.Errors.Submit(TestEnvironment.Anna, Guid.NewGuid(), TestEnvironment.Hall1, env.ScanCode, "x");
        Assert.IsTrue(unreadable.Successful, unreadable.Reason);
        Assert.AreEqual(string.Empty, unreadable.Value!.Error.LocationPath);
    }

    [TestMethod]
    public void Validator_only_requires_the_location_when_asked_to()
    {
        var required = ErrorReportValidator.Validate(null, Guid.NewGuid(), "x");
        var notRequired = ErrorReportValidator.Validate(null, Guid.NewGuid(), "x", locationRequired: false);

        Assert.IsTrue(required.Any(error => error.Field == "LocationId"));
        Assert.IsFalse(notRequired.Any(error => error.Field == "LocationId"));
    }
}
