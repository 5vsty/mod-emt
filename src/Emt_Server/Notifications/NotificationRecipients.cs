using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>The kinds of notifications of EMT (BR-45). Each kind is a notification type of the Notifications module. Since FEATURE-2026-007 there is one: a new error.</summary>
public static class NotificationKinds
{
    public const string NEW_ERROR = "NEW_ERROR";
}

/// <summary>One notification to create: the recipient and what it says.</summary>
/// <param name="TicketStatus">the status of the ticket of the error when the notification is created (Open, InProgress, Done), empty without a ticket or when it is not known.</param>
public readonly record struct NotificationMessage(Guid UserId, string Kind, string Detail, string TicketStatus = "");

/// <summary>
/// The custom fields of a notification that follow the error (FEATURE-2026-010 N-02), all text: <see cref="ErrorStatus"/> is the wire value of the status (NEW, ACKNOWLEDGED, IN_PROGRESS, RESOLVED, CLOSED, REJECTED, CANCELLED),
/// <see cref="TicketNumber"/> the number of the ticket or empty, <see cref="TicketStatus"/> Open, InProgress, Done or empty.
/// </summary>
public readonly record struct NotificationFields(string ErrorStatus, string TicketNumber, string TicketStatus)
{
    public const string ERROR_STATUS_KEY = "ErrorStatus";
    public const string TICKET_NUMBER_KEY = "TicketNumber";
    public const string TICKET_STATUS_KEY = "TicketStatus";

    /// <param name="ticketStatus">the status of the ticket as the ticketing module has it now; a value that is none of the three (the ticket is gone, or it is not known) is empty.</param>
    public static NotificationFields Of(ErrorRecord error, string ticketStatus) => new(error.Status.ToWire(), error.TicketNumber ?? string.Empty, IsKnownTicketStatus(ticketStatus) ? ticketStatus : string.Empty);

    public static bool IsKnownTicketStatus(string status) => status is TicketStatuses.OPEN or TicketStatuses.IN_PROGRESS or TicketStatuses.DONE;

    /// <summary>The fields to write. A ticket whose status is not known now (it was archived and is gone from the ticketing module, or it is not read yet) keeps the status the notification has: it is not overwritten with an empty one.</summary>
    public IReadOnlyDictionary<string, string> ToDictionary()
    {
        var fields = new Dictionary<string, string> { [ERROR_STATUS_KEY] = ErrorStatus, [TICKET_NUMBER_KEY] = TicketNumber };
        if (TicketNumber.Length == 0 || TicketStatus.Length > 0)
        {
            fields[TICKET_STATUS_KEY] = TicketStatus;
        }

        return fields;
    }
}

/// <summary>
/// Who is told about a change of an error (FEATURE-2026-007, FR-B2, FR-B9). A pure function of the error, so the rules are easy to test.
/// </summary>
public static class NotificationRecipients
{
    /// <param name="hasPermission">user, permission → true when the user has the permission now.</param>
    /// <param name="getManagers">all users with the permission Manage-Errors.</param>
    public static List<NotificationMessage> Resolve(ErrorRecord error, ErrorChangeType changeType, Func<Guid, string, bool> hasPermission, Func<IReadOnlyCollection<Guid>> getManagers)
    {
        // only a new error, or one that is active again because its ticket was opened again (its notifications went to the history when it ended), is told, to the error managers; the
        // reporter sees what happens to the error on the button of the operator page, so no other change is told (assignment, status, note, severity, ticket)
        if (changeType != ErrorChangeType.Created && !(changeType == ErrorChangeType.Updated && error.WasJustReopened()))
        {
            return [];
        }

        // the reporter reported it, so even a reporter who is a manager is not told
        return getManagers().Where(user => user != error.ReporterUserId).Distinct().Select(user => new NotificationMessage(user, NotificationKinds.NEW_ERROR, string.Empty)).ToList();
    }
}
