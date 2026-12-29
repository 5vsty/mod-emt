using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using IClient = FSDEV.FES.Server.Client.IClient;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>Sends a message to one websocket.</summary>
public interface IWorkstationSender
{
    bool TrySendToWebsocket(Guid websocketId, JArray message);
}

public class FesWorkstationSender : IWorkstationSender
{
    private readonly IClient FesClient;

    public FesWorkstationSender(IClient fesClient)
    {
        FesClient = fesClient;
    }

    public bool TrySendToWebsocket(Guid websocketId, JArray message) => FesClient.TrySendToWebsocket(websocketId, message);
}

/// <summary>
/// Pushes funcWorkstationChanged to the subscribed websockets whose user still has Read-Workstations; the permission is evaluated again
/// for every push (05 ADR-005, AC-23, AC-47). Nothing is broadcast. A websocket whose user lost the permission is unsubscribed.
/// </summary>
public class WorkstationPushService : IWorkstationObserver
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationPushService)}]";

    private readonly IWorkstationSender Sender;
    private readonly WorkstationSubscriberRegistry Subscribers;
    private readonly Func<Guid, bool> CanRead;
    private readonly WorkstationConfig Config;
    private readonly IWorkstationLocationDirectory? Locations;
    private readonly Func<Guid, string?>? TemplateNames;

    /// <param name="locations">Gives the summary its LocationName (FEATURE-2026-005); null = LocationName is always ''.</param>
    /// <param name="templateNames">FEATURE-2026-007: gives the summary its TemplateName (the current name of a template); null = always ''.</param>
    public WorkstationPushService(IWorkstationSender sender, WorkstationSubscriberRegistry subscribers, Func<Guid, bool> canRead, WorkstationConfig config, IWorkstationLocationDirectory? locations = null,
        Func<Guid, string?>? templateNames = null)
    {
        Sender = sender;
        Subscribers = subscribers;
        CanRead = canRead;
        Config = config;
        Locations = locations;
        TemplateNames = templateNames;
    }

    /// <param name="resolveLocationName">The current name of a location of GroupManager, null when unknown (see <see cref="WorkstationRecord.ToSummaryJson"/>).</param>
    /// <param name="resolveTemplateName">FEATURE-2026-007: the current name of a template, null when unknown.</param>
    public static JArray CreateMessage(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType, WorkstationConfig config, Func<Guid, string?>? resolveLocationName = null,
        Func<Guid, string?>? resolveTemplateName = null) => new()
    {
        new JObject
        {
            [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
            [WorkstationConstants.Push.CHANGED] = workstationId.ToString(),
            ["ChangeType"] = changeType.ToString(),
            ["Workstation"] = workstation?.ToSummaryJson(config, resolveLocationName, resolveTemplateName) ?? (JToken)JValue.CreateNull(),
        },
    };

    /// <summary>
    /// FEATURE-2026-007: also called when a template was renamed, for every workstation using it (not written, same Version), so the
    /// summary brings the new TemplateName (07 §2.1).
    /// </summary>
    public void OnWorkstationChanged(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType)
    {
        // the name is only needed when the workstation has a location
        var locationName = workstation?.LocationId is not null ? WorkstationLocationNames.CreateResolver(Locations) : null;
        var message = CreateMessage(workstationId, workstation, changeType, Config, locationName, TemplateNames);

        foreach (var (websocketId, userId) in Subscribers.GetAll())
        {
            if (!CanRead(userId))
            {
                Subscribers.Remove(websocketId);
                Logging.Log(LogLevel.Info, $"{LOG_PREFIX} User {userId} lost Read-Workstations, websocket {websocketId} is no longer subscribed");
                continue;
            }

            if (!Sender.TrySendToWebsocket(websocketId, message))
            {
                // the websocket is gone; FES normally tells us through the session removed handler
                Subscribers.Remove(websocketId);
                Logging.Log(LogLevel.Debug, $"{LOG_PREFIX} Could not push to websocket {websocketId}, it is no longer subscribed");
            }
        }
    }
}
