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
}
