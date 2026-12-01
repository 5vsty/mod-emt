using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>Operating status of a workstation (FR-18, BR-20). The wire value is the name of the member (OQ-C1).</summary>
public enum WorkstationStatus
{
    Running,
    Stopped,
    Maintenance,
}

public enum WorkstationChangeType
{
    Created,
    Updated,
    Deleted,
}

public static class WorkstationStatusExtensions
{
    public static string ToWire(this WorkstationStatus status) => status.ToString();

    /// <summary>Only the three exact wire values are accepted (no numbers, no other casing).</summary>
    public static bool TryParse([NotNullWhen(true)] string? value, out WorkstationStatus status)
    {
        switch (value)
        {
            case nameof(WorkstationStatus.Running):
                status = WorkstationStatus.Running;
                return true;
            case nameof(WorkstationStatus.Stopped):
                status = WorkstationStatus.Stopped;
                return true;
            case nameof(WorkstationStatus.Maintenance):
                status = WorkstationStatus.Maintenance;
                return true;
            default:
                status = WorkstationStatus.Running;
                return false;
        }
    }
}
