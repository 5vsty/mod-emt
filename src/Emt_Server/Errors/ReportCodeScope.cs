using Newtonsoft.Json.Linq;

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

/// <summary>
/// The workstation of the reporting user (FEATURE-2026-006, FR-01): the active workstation the user is the current user of (BR-01); the first by
/// code when data written before BR-02 has several (BR-02).
/// </summary>
/// <param name="PlaceText">"HallLabel / FloorLabel" of the position on the drawing; empty when the workstation has no position (BR-04).</param>
public sealed record ReportWorkstation(Guid Id, string Code, string Name, string PlaceText)
{
    /// <summary>The "Workstation" block of the report form reply: WorkstationId, Code, Name, PlaceText.</summary>
    public JObject ToJson() => new()
    {
        ["WorkstationId"] = Id.ToString(),
        ["Code"] = Code,
        ["Name"] = Name,
        ["PlaceText"] = PlaceText,
    };
}

/// <param name="CodeIds">The codes assigned to the user's workstation; empty unless <see cref="Kind"/> is <see cref="ReportScopeKind.Assigned"/>.</param>
/// <param name="Workstation">The user's workstation (FEATURE-2026-006); only set when <see cref="Kind"/> is <see cref="ReportScopeKind.Assigned"/>.</param>
public readonly record struct ReportCodeScope(ReportScopeKind Kind, IReadOnlySet<Guid> CodeIds, ReportWorkstation? Workstation = null)
{
    private static readonly IReadOnlySet<Guid> NoCodes = new HashSet<Guid>();

    public static ReportCodeScope All => new(ReportScopeKind.All, NoCodes);

    public static ReportCodeScope Unavailable => new(ReportScopeKind.Unavailable, NoCodes);

    public static ReportCodeScope Assigned(IReadOnlySet<Guid> codeIds, ReportWorkstation? workstation = null) => new(ReportScopeKind.Assigned, codeIds, workstation);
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
