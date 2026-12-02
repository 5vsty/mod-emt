namespace FSDEV.MOD.Emt.Emt.Domain;

/// <summary>
/// What EMT knows about the ticket of an error (docs/TICKETING-INTEGRATION-PLAN.md, option A): the ticket is created in the ticketing module
/// and points back to the error, EMT only reads it from the ILP states of that module.
/// </summary>
/// <param name="TicketGuid">the unique id of the ticket.</param>
/// <param name="TicketNumber">the number people see (TI00000001).</param>
/// <param name="Status">Open, InProgress or Done, as the ticketing module writes it.</param>
/// <param name="AssigneeUserId">the user the ticket is assigned to, null when it is not assigned.</param>
/// <param name="Archived">an archived ticket is applied like any other (the ticketing module normally deletes it from ILP when it archives it).</param>
public sealed record TicketSnapshot(Guid TicketGuid, string TicketNumber, string Status, Guid? AssigneeUserId, bool Archived);

/// <summary>The status values of a ticket of the ticketing module.</summary>
public static class TicketStatuses
{
    public const string OPEN = "Open";
    public const string IN_PROGRESS = "InProgress";
    public const string DONE = "Done";
    /// <summary>Not a status of the ticketing module: what the error shows when its ticket is gone (archived).</summary>
    public const string ARCHIVED = "Archived";
}

/// <summary>
/// How the status of an error follows its ticket (plan 4.3). The error is only moved forward, never back, and an error in a final status
/// (closed, rejected, cancelled) is left alone. A pure function, so the rules are easy to test.
/// </summary>
public static class TicketStatusMapping
{
    /// <summary>The status the error gets because of the ticket, or null when it stays as it is.</summary>
    public static ErrorStatus? GetTarget(ErrorStatus current, string ticketStatus, bool hasAssignee)
    {
        if (ErrorLifecycle.IsFinal(current))
        {
            return null;
        }

        ErrorStatus? target = ticketStatus switch
        {
            TicketStatuses.DONE => ErrorStatus.Resolved,
            TicketStatuses.IN_PROGRESS => ErrorStatus.InProgress,
            // an open ticket means somebody took the error over once it has an assignee
            TicketStatuses.OPEN when hasAssignee => ErrorStatus.Acknowledged,
            _ => null,
        };

        if (target is null || Rank(target.Value) <= Rank(current))
        {
            return null;
        }

        return target;
    }

    private static int Rank(ErrorStatus status)
    {
        return status switch
        {
            ErrorStatus.New => 0,
            ErrorStatus.Acknowledged => 1,
            ErrorStatus.InProgress => 2,
            ErrorStatus.Resolved => 3,
            _ => 4,
        };
    }
}
