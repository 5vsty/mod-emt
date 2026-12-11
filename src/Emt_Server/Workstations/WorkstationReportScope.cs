using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// The codes a user may report are the codes of the active workstations the user is the current user of (FEATURE-2026-003, BR-05);
/// a user at no active workstation reports from every code, as before (FR-07). Read from the index in memory, never from ILP.
/// </summary>
public sealed class WorkstationReportScope : IReportCodeScope
{
    private readonly WorkstationIndex Index;
    private readonly WorkstationConfig Config;

    /// <param name="config">The labels of the halls and floors for the place text of the workstation (FEATURE-2026-006); without it the names of the drawing are used.</param>
    public WorkstationReportScope(WorkstationIndex index, WorkstationConfig? config = null)
    {
        Index = index;
        Config = config ?? WorkstationConfig.Disabled;
    }

    /// <summary>
    /// The codes of the user's workstations and, since FEATURE-2026-006, the workstation itself (FR-01, BR-01, BR-02); the place text has the same
    /// labels as the Hall/Floor column of the workstation table.
    /// </summary>
    public ReportCodeScope GetFor(Guid userId)
    {
        // one read: the codes and the workstation belong together (critic m1)
        if (Index.GetAssignment(userId, out var record) is not { } codeIds || record is null)
        {
            return ReportCodeScope.All;
        }

        var workstation = new ReportWorkstation(record.Id, record.Code, record.Name, Config.GetHallFloorLabel(record.Position));
        return ReportCodeScope.Assigned(codeIds, workstation);
    }

    /// <summary>
    /// The scope the error part of EMT uses (ADR-03): null when the workstations are disabled (nothing is filtered), the scope of the module
    /// when it runs, and <see cref="UnavailableReportScope"/> when the workstations are enabled but could not be started.
    /// </summary>
    /// <param name="enabled">Workstation.Enabled of the module config.</param>
    /// <param name="module">The result of <see cref="WorkstationModule.TryStart"/>.</param>
    public static IReportCodeScope? Choose(bool enabled, WorkstationModule? module)
    {
        if (!enabled)
        {
            return null;
        }

        return module?.ReportScope ?? new UnavailableReportScope();
    }
}

/// <summary>The workstations are enabled but not usable: nobody knows whose workstation has which codes, so nobody can report (Q-08, OQ-02).</summary>
public sealed class UnavailableReportScope : IReportCodeScope
{
    public ReportCodeScope GetFor(Guid userId) => ReportCodeScope.Unavailable;
}
