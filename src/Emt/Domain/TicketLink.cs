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
/// <param name="Resolution">Completed or Rejected while the ticket is done; empty otherwise and for a ticket of an older ticketing module.</param>
/// <param name="Reason">why the ticket was rejected; empty when it was not.</param>
public sealed record TicketSnapshot(Guid TicketGuid, string TicketNumber, string Status, Guid? AssigneeUserId, bool Archived, string Resolution = "", string Reason = "");

/// <summary>The status values of a ticket of the ticketing module.</summary>
public static class TicketStatuses
{
    public const string OPEN = "Open";
    public const string IN_PROGRESS = "InProgress";
    public const string DONE = "Done";
}

/// <summary>Why a ticket of the ticketing module is done.</summary>
public static class TicketResolutions
{
    public const string REJECTED = "Rejected";
}
