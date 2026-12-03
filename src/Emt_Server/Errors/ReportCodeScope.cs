namespace FSDEV.MOD.Emt.Emt_Server.Errors;

/// <summary>Which error codes a user may report (FEATURE-2026-003).</summary>
public enum ReportScopeKind
{
    /// <summary>Every code the report form offers, as before the workstations had error codes.</summary>
    All,

    /// <summary>Only the codes of the user's workstation (<see cref="ReportCodeScope.CodeIds"/>).</summary>
    Assigned,

    /// <summary>The workstations are enabled but could not be started: nothing can be reported (fail closed, Q-08).</summary>
    Unavailable,
}

/// <param name="CodeIds">The codes assigned to the user's workstation; empty unless <see cref="Kind"/> is <see cref="ReportScopeKind.Assigned"/>.</param>
public readonly record struct ReportCodeScope(ReportScopeKind Kind, IReadOnlySet<Guid> CodeIds)
{
    private static readonly IReadOnlySet<Guid> NoCodes = new HashSet<Guid>();

    public static ReportCodeScope All => new(ReportScopeKind.All, NoCodes);

    public static ReportCodeScope Unavailable => new(ReportScopeKind.Unavailable, NoCodes);

    public static ReportCodeScope Assigned(IReadOnlySet<Guid> codeIds) => new(ReportScopeKind.Assigned, codeIds);
}

/// <summary>
/// Tells <see cref="ErrorService"/> which codes a user may report. Implemented by the workstation part of EMT, so the error part does not
/// depend on it (ADR-02). Must not check any workstation permission: the reporting user needs none (BR-11).
/// </summary>
public interface IReportCodeScope
{
    /// <param name="userId">The user of the session.</param>
    ReportCodeScope GetFor(Guid userId);
}
