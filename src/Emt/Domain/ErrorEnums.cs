namespace FSDEV.MOD.Emt.Emt.Domain;

public enum ErrorStatus
{
    New,
    Acknowledged,
    InProgress,
    Resolved,
    Closed,
    Rejected,
    Cancelled,
}

/// <summary>The severity of an error code and of an error: the three severity levels of the notification types of Horizon (FEATURE-2026-008, 1.9).</summary>
public enum Severity
{
    Info,
    Warning,
    Error,
}

/// <summary>What a user may do with an error (AllowedActions of the detail response): create a ticket and resolve (error manager), cancel (the reporter).</summary>
public enum ErrorAction
{
    CreateTicket,
    Resolve,
    Cancel,
}

/// <summary>
/// Conversion between the enums and the strings used on ILP / in the frontend contract (07 §2.1).
/// </summary>
public static class ErrorEnumExtensions
{
    public static string ToWire(this ErrorStatus status) => status switch
    {
        ErrorStatus.New => "NEW",
        ErrorStatus.Acknowledged => "ACKNOWLEDGED",
        ErrorStatus.InProgress => "IN_PROGRESS",
        ErrorStatus.Resolved => "RESOLVED",
        ErrorStatus.Closed => "CLOSED",
        ErrorStatus.Rejected => "REJECTED",
        ErrorStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static bool TryParseStatus(string? value, out ErrorStatus status)
    {
        switch (value)
        {
            case "NEW": status = ErrorStatus.New; return true;
            case "ACKNOWLEDGED": status = ErrorStatus.Acknowledged; return true;
            case "IN_PROGRESS": status = ErrorStatus.InProgress; return true;
            case "RESOLVED": status = ErrorStatus.Resolved; return true;
            case "CLOSED": status = ErrorStatus.Closed; return true;
            case "REJECTED": status = ErrorStatus.Rejected; return true;
            case "CANCELLED": status = ErrorStatus.Cancelled; return true;
            default: status = default; return false;
        }
    }

    public static string ToWire(this Severity severity) => severity switch
    {
        Severity.Info => "Info",
        Severity.Warning => "Warning",
        Severity.Error => "Error",
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, null),
    };

    public static bool TryParseSeverity(string? value, out Severity severity)
    {
        switch (value)
        {
            case "Info": severity = Severity.Info; return true;
            case "Warning": severity = Severity.Warning; return true;
            case "Error": severity = Severity.Error; return true;
            // "Critical" of older error codes, errors and requests: there is no such severity any more, it is an error (FEATURE-2026-008, 1.9)
            case "Critical": severity = Severity.Error; return true;
            default: severity = default; return false;
        }
    }

    public static string ToWire(this ErrorAction action) => action.ToString();
}
