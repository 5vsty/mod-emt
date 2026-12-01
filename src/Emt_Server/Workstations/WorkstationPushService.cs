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

    public WorkstationPushService(IWorkstationSender sender, WorkstationSubscriberRegistry subscribers, Func<Guid, bool> canRead, WorkstationConfig config)
    {
        Sender = sender;
        Subscribers = subscribers;
        CanRead = canRead;
        Config = config;
    }

    public static JArray CreateMessage(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType, WorkstationConfig config) => new()
    {
        new JObject
        {
            [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
            [WorkstationConstants.Push.CHANGED] = workstationId.ToString(),
            ["ChangeType"] = changeType.ToString(),
            ["Workstation"] = workstation?.ToSummaryJson(config) ?? (JToken)JValue.CreateNull(),
        },
    };

    public void OnWorkstationChanged(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType)
    {
        var message = CreateMessage(workstationId, workstation, changeType, Config);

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
