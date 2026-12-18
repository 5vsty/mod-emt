using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Security;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Errors;

/// <summary>
/// Pushes changes to the users who may see them: the error managers and the reporter of the error. Nobody else gets the data (NFR-03).
/// </summary>
public class ErrorPushService : IErrorObserver
{
    private readonly IPushSender Sender;
    private readonly EmtPermissionService Permissions;

    /// <summary>Ticket id → status of the ticket as the ticketing module has it; the summary of an error carries it (TicketStatus, ButtonState). null = no ticketing.</summary>
    public Func<Guid, string>? TicketStatusOf { get; set; }

    public ErrorPushService(IPushSender sender, EmtPermissionService permissions)
    {
        Sender = sender;
        Permissions = permissions;
    }

    public void OnErrorChanged(ErrorRecord error, ErrorChangeType changeType)
    {
        var recipients = Permissions.GetUsersWithPermission(Constants.Permissions.MANAGE_ERRORS).ToHashSet();

        // the reporter sees the own error read only, but only while the reporter may still report
        if (Permissions.HasPermission(error.ReporterUserId, Constants.Permissions.REPORT_ERRORS))
        {
            _ = recipients.Add(error.ReporterUserId);
        }

        if (recipients.Count == 0)
        {
            return;
        }

        Sender.SendToUsers(recipients, new JArray
        {
            new JObject
            {
                [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
                [Constants.Frontend.Push.ERROR_CHANGED] = error.Id.ToString(),
                ["ErrorId"] = error.Id.ToString(),
                ["ChangeType"] = (changeType == ErrorChangeType.Refreshed ? ErrorChangeType.Updated : changeType).ToString(),
                ["Error"] = error.ToSummaryJson(false, error.GetTicketStatus(TicketStatusOf)),
            }
        });
    }

    /// <summary>Tells the pages of one user to open the detail of an error (button of a notification). The page asks for the detail like for every other, so the permission is checked there.</summary>
    public void SendOpenError(Guid userId, Guid errorId) =>
        Sender.SendToUsers([userId], new JArray
        {
            new JObject
            {
                [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
                [Constants.Frontend.Push.OPEN_ERROR] = errorId.ToString(),
                ["ErrorId"] = errorId.ToString(),
            }
        });

    /// <summary>Tells the pages of one user to open the ticket draft of an error (button "Create ticket" of a notification). The page asks for the detail first, so the permission is checked there.</summary>
    public void SendCreateTicket(Guid userId, Guid errorId) =>
        Sender.SendToUsers([userId], new JArray
        {
            new JObject
            {
                [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
                [Constants.Frontend.Push.CREATE_TICKET] = errorId.ToString(),
                ["ErrorId"] = errorId.ToString(),
            }
        });

    /// <summary>Tells everybody who uses the catalog (report form, catalog page) that it changed.</summary>
    public void SendErrorCodesChanged(long version)
    {
        var recipients = Permissions.GetUsersWithPermission(Constants.Permissions.REPORT_ERRORS).ToHashSet();
        recipients.UnionWith(Permissions.GetUsersWithPermission(Constants.Permissions.MANAGE_CATALOG));

        if (recipients.Count == 0)
        {
            return;
        }

        Sender.SendToUsers(recipients, new JArray
        {
            new JObject
            {
                [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
                [Constants.Frontend.Push.ERROR_CODES_CHANGED] = version,
            }
        });
    }
}
