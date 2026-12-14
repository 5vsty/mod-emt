namespace FSDEV.MOD.Emt.Emt.Domain;

/// <summary>The state of the button of an error on the operator page (FEATURE-2026-007, 02-ba-design-AB 4.1): derived, never stored.</summary>
public static class ButtonStates
{
    /// <summary>The error is reported, there is no ticket yet.</summary>
    public const string REPORTED = "REPORTED";
    public const string TICKET_CREATED = "TICKET_CREATED";
    public const string IN_PROGRESS = "IN_PROGRESS";

    /// <summary>The error is ended: the button is normal again.</summary>
    public const string NONE = "";
}

/// <summary>
/// The only place that knows which status changes are allowed (FEATURE-2026-007, B1). An error is active (NEW, and the ACKNOWLEDGED / IN_PROGRESS of older
/// data) until it is resolved (by an error manager, or because its ticket is done or gone) or cancelled (by its reporter). CLOSED and REJECTED are only read.
/// </summary>
public static class ErrorLifecycle
{
    /// <summary>Resolved, cancelled, and the closed / rejected of older data: nothing can change any more.</summary>
    public static bool IsEnded(ErrorStatus status) => status is ErrorStatus.Resolved or ErrorStatus.Closed or ErrorStatus.Rejected or ErrorStatus.Cancelled;

    public static bool IsActive(ErrorStatus status) => !IsEnded(status);

    public static bool TryGetTarget(ErrorStatus from, ErrorAction action, out ErrorStatus to)
    {
        to = default;
        if (!IsActive(from))
        {
            return false;
        }

        switch (action)
        {
            case ErrorAction.Resolve:
                to = ErrorStatus.Resolved;
                return true;
            case ErrorAction.Cancel:
                to = ErrorStatus.Cancelled;
                return true;
            default:
                return false;
        }
    }

    /// <summary>The state of the button of the error; <paramref name="ticketStatus"/> is the status of the ticket read from the ticketing module (empty when there is none or it is not known yet).</summary>
    public static string GetButtonState(ErrorStatus status, bool hasTicket, string ticketStatus)
    {
        if (IsEnded(status))
        {
            return ButtonStates.NONE;
        }

        if (!hasTicket)
        {
            return ButtonStates.REPORTED;
        }

        return string.Equals(ticketStatus, TicketStatuses.IN_PROGRESS, StringComparison.Ordinal) ? ButtonStates.IN_PROGRESS : ButtonStates.TICKET_CREATED;
    }

    /// <summary>
    /// The actions the given user may execute on the error right now (used for AllowedActions in the detail response): an error manager may create the
    /// ticket (as long as there is none) and resolve, the reporter may cancel as long as there is no ticket.
    /// </summary>
    public static List<ErrorAction> GetAllowedActions(ErrorStatus status, bool isManager, bool isReporter, bool hasTicket)
    {
        var result = new List<ErrorAction>();
        if (!IsActive(status))
        {
            return result;
        }

        if (isManager && !hasTicket)
        {
            result.Add(ErrorAction.CreateTicket);
        }

        if (isManager)
        {
            result.Add(ErrorAction.Resolve);
        }

        if (isReporter && !hasTicket)
        {
            result.Add(ErrorAction.Cancel);
        }

        return result;
    }
}
