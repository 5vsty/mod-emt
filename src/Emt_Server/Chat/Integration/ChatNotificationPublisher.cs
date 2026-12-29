using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Notifications.Notifications;
using FSDEV.MOD.Notifications.Notifications_Client;
using System.Diagnostics.CodeAnalysis;
using NotificationConstants = FSDEV.MOD.Notifications.Notifications.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>The channel to the Notifications module. Implementations never throw; a failure is a return value.</summary>
public interface IChatNotificationPublisher
{
    bool TryPublish(ChatTopic topic, Guid recipientId, string senderName, [NotNullWhen(true)] out string? notificationId);

    /// <summary>true also when the notification is not active any more.</summary>
    bool TryArchive(string notificationId);
}

/// <summary>
/// Writes "new message" notifications with a client of its own, so the chat and the notifications of the errors do not disturb each other.
/// The text of the message is never part of it. Without the Notifications module, or with one that cannot keep a notification from everybody
/// else, nothing is created.
/// </summary>
public sealed class ChatNotificationPublisher : IChatNotificationPublisher
{
    private const string LOG_PREFIX = $"[{nameof(ChatNotificationPublisher)}]";
    internal const string TYPE = "EMT_NOTIF_CHAT_MESSAGE";
    private const string INSTRUCTIONS_KEY = "EMT_NOTIF_CHAT_INSTRUCTIONS";
    private const string OPEN_KEY = "OPEN";
    private const string OPEN_LABEL = "EMT_NOTIFICATION_OPEN";
    private const string SEVERITY_INFO = "INFO";

    private readonly IClientController Ilp;
    private readonly string ApplicationName;
    private readonly Guid FacilityId;
    private readonly BackgroundQueue Queue;
    private readonly object ClientLock = new();
    private Notifications_Client? Client;
    private bool ButtonsRegistered;

    public ChatNotificationPublisher(IClientController ilp, string applicationName, Guid facilityId, BackgroundQueue queue)
    {
        Ilp = ilp;
        ApplicationName = applicationName;
        FacilityId = facilityId;
        Queue = queue;
    }

    /// <summary>Called with the user and the topic when the recipient pressed "Open".</summary>
    public Action<Guid, Guid>? OpenRequested { get; set; }

    public bool TryPublish(ChatTopic topic, Guid recipientId, string senderName, [NotNullWhen(true)] out string? notificationId)
    {
        notificationId = null;
        try
        {
            if (!TryGetClient(out var client))
            {
                return false;
            }

            if (!client.SupportsRecipients)
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The Notifications module does not support recipients, no notification is created");
                return false;
            }

            // the field names are the ones of the notifications of the errors, so both fit into the same columns
            var customFields = new Dictionary<string, object>
            {
                ["ErrorNumber"] = topic.Reference,
                ["CodeTitle"] = topic.Title,
                ["CodeTitle_de"] = topic.Title,
                ["CodeTitle_en"] = topic.Title,
                ["LocationPath"] = topic.Context.Length == 0 ? "-" : topic.Context,
                ["ActorName"] = senderName,
            };

            if (!TryEnsureType(client, customFields.Keys) || !client.TryCreateNotification(TYPE, topic.Id, FacilityId, recipientId, customFields, out var id))
            {
                ResetClient();
                return false;
            }

            notificationId = id.ToString();
            return true;
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The notification for {recipientId} could not be created");
            ResetClient();
            return false;
        }
    }

    public bool TryArchive(string notificationId)
    {
        try
        {
            if (!Guid.TryParse(notificationId, out var id) || !Ilp.TryGetState($"{NotificationConstants.Ilp.Paths.NOTIFICATIONS}/{notificationId}", out _))
            {
                return true;
            }

            if (TryGetClient(out var client) && client.TryArchiveNotification(id))
            {
                return true;
            }
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Notification {notificationId} could not be archived");
        }

        ResetClient();
        return false;
    }

    /// <summary>
    /// What a button does is only known to the running application: after a start, and after the client was dropped, the button of the existing
    /// type is registered again, otherwise a click on an older notification does nothing. false = try again later.
    /// </summary>
    public bool TryRegisterExistingType()
    {
        try
        {
            lock (ClientLock)
            {
                if (ButtonsRegistered && Client is not null)
                {
                    return true;
                }

                if (!TryGetClient(out var client))
                {
                    return false;
                }

                // no type yet: it is created, with its button, together with the first notification
                if (client.NotificationTypeExists(TYPE))
                {
                    client.TryRegisterButtons(TYPE, CreateButtons());
                    ButtonsRegistered = true;
                }

                return true;
            }
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The button of the notifications could not be registered");
            ResetClient();
            return false;
        }
    }

    private bool TryEnsureType(Notifications_Client client, IEnumerable<string> customFieldNames)
    {
        lock (ClientLock)
        {
            if (client.NotificationTypeExists(TYPE))
            {
                if (!ButtonsRegistered)
                {
                    client.TryRegisterButtons(TYPE, CreateButtons());
                    ButtonsRegistered = true;
                }

                return true;
            }

            if (!client.TryCreateNotificationType(TYPE, TYPE, INSTRUCTIONS_KEY, SEVERITY_INFO, customFieldNames.ToDictionary(name => name, _ => (object)string.Empty), CreateButtons()))
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The notification type {TYPE} could not be created");
                return false;
            }

            ButtonsRegistered = true;
            return true;
        }
    }

    private List<ActionButton> CreateButtons() => [new(OPEN_KEY, OPEN_LABEL, HandleOpen)];

    /// <summary>Called on the thread of the ILP client, so the work is handed over at once.</summary>
    internal void HandleOpen(Guid userId, Notification notification)
    {
        if (notification.RecipientUserId != userId)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} User {userId} pressed Open on a notification of another user, ignored");
            return;
        }

        var topicId = notification.ReferencedId;
        Queue.Enqueue(() => OpenRequested?.Invoke(userId, topicId));
    }

    private bool TryGetClient([NotNullWhen(true)] out Notifications_Client? client)
    {
        lock (ClientLock)
        {
            // skipInitialCleanUp: the notifications of other modules must stay
            if (Client is null && Notifications_Client.TryCreateNotificationClient(ApplicationName, Ilp, out var created, true))
            {
                Client = created;
            }

            client = Client;
            return client is not null;
        }
    }

    private void ResetClient()
    {
        lock (ClientLock)
        {
            Client = null;
            ButtonsRegistered = false;
        }
    }
}
