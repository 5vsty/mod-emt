using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>The kinds of notifications of EMT (BR-45). Each kind is a notification type of the Notifications module. Since FEATURE-2026-007 there is one: a new error.</summary>
public static class NotificationKinds
{
    public const string NEW_ERROR = "NEW_ERROR";
}

/// <summary>One notification to create: the recipient and what it says.</summary>
public readonly record struct NotificationMessage(Guid UserId, string Kind, string Detail);

/// <summary>
/// Who is told about a change of an error (FEATURE-2026-007, FR-B2, FR-B9). A pure function of the error, so the rules are easy to test.
/// </summary>
public static class NotificationRecipients
{
    /// <param name="hasPermission">user, permission → true when the user has the permission now.</param>
    /// <param name="getManagers">all users with the permission Manage-Errors.</param>
    public static List<NotificationMessage> Resolve(ErrorRecord error, ErrorChangeType changeType, Func<Guid, string, bool> hasPermission, Func<IReadOnlyCollection<Guid>> getManagers)
    {
        // only a new error is told, to the error managers; the reporter sees what happens to the error on the button of the operator page, so no change of the error is
        // told (assignment, status, note, severity, ticket)
        if (changeType != ErrorChangeType.Created)
        {
            return [];
        }

        // the reporter just reported it, so even a reporter who is a manager is not told
        return getManagers().Where(user => user != error.ReporterUserId).Distinct().Select(user => new NotificationMessage(user, NotificationKinds.NEW_ERROR, string.Empty)).ToList();
    }
}
