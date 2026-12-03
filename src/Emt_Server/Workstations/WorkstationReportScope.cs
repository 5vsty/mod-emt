using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// The codes a user may report are the codes of the active workstations the user is the current user of (FEATURE-2026-003, BR-05);
/// a user at no active workstation reports from every code, as before (FR-07). Read from the index in memory, never from ILP.
/// </summary>
public sealed class WorkstationReportScope : IReportCodeScope
{
    private readonly WorkstationIndex Index;

    public WorkstationReportScope(WorkstationIndex index)
    {
        Index = index;
    }

    public ReportCodeScope GetFor(Guid userId) =>
        Index.GetAssignedErrorCodeIds(userId) is { } codeIds ? ReportCodeScope.Assigned(codeIds) : ReportCodeScope.All;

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
