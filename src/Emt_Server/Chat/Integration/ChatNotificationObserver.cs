using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Chat;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>
/// Tells the managers about a message of a reporter: at most one active notification for each manager and conversation, and none for somebody
/// who reads the message within a few seconds. It is archived when that manager reads the conversation, when any manager answers and when the
/// conversation is deleted. Everything runs in the background, sending a message never waits for the Notifications module.
/// </summary>
public sealed class ChatNotificationObserver : IChatObserver
{
    private const string LOG_PREFIX = $"[{nameof(ChatNotificationObserver)}]";
    internal static readonly TimeSpan PublishDelay = TimeSpan.FromSeconds(5);

    private readonly ChatService Chat;
    private readonly IChatAccess Access;
    private readonly IChatNotificationPublisher Publisher;
    private readonly BackgroundQueue Queue;

    /// <summary>Notifications of deleted conversations that could not be archived yet. Only used by jobs of the queue.</summary>
    private readonly HashSet<string> LeftOver = [];

    public ChatNotificationObserver(ChatService chat, IChatAccess access, IChatNotificationPublisher publisher, BackgroundQueue queue)
    {
        Chat = chat;
        Access = access;
        Publisher = publisher;
        Queue = queue;
    }

    public void OnMessageAdded(ChatTopic topic, ChatConversation conversation, ChatMessage message)
    {
        if (message.Side == ChatSide.Agent)
        {
            Queue.Enqueue(() => ArchiveActive(topic.Id));
            return;
        }

        Queue.EnqueueAfter(PublishDelay, () => Publish(topic, message));
    }

    public void OnRead(Guid topicId, Guid userId) => Queue.Enqueue(() =>
    {
        // read in part only: there is still something to tell
        if (Chat.GetUnread(userId, topicId) == 0)
        {
            ArchiveActive(topicId, userId);
        }
    });

    public void OnConversationDeleted(Guid topicId, ChatTopic? topic, ChatConversation? conversation)
    {
        if (conversation is { NotificationIds.IsEmpty: false })
        {
            Queue.Enqueue(() => ArchiveOrKeep(conversation.NotificationIds.Values));
        }
    }

    /// <summary>Tries the notifications again that could not be archived when their conversation was deleted.</summary>
    public void RetryLeftOver() => Queue.Enqueue(() => ArchiveOrKeep([.. LeftOver]));

    private void Publish(ChatTopic topic, ChatMessage message)
    {
        foreach (var agentId in Access.GetAgents())
        {
            if (agentId == topic.OwnerUserId
                || Chat.GetUnread(agentId, topic.Id) == 0
                || !Chat.TryGetConversation(topic.Id, out var conversation)
                || conversation.NotificationIds.ContainsKey(agentId))
            {
                continue;
            }

            if (!Publisher.TryPublish(topic, agentId, message.UserName, out var notificationId))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} No notification for {agentId} about conversation {topic.Id}");
                continue;
            }

            // nobody would archive a notification that is not remembered (the conversation was deleted meanwhile, or ILP refused)
            if (!Chat.TrySetNotification(topic.Id, agentId, notificationId))
            {
                ArchiveOrKeep([notificationId]);
            }
        }
    }

    /// <param name="onlyUserId">null = the notifications of everybody.</param>
    private void ArchiveActive(Guid topicId, Guid? onlyUserId = null)
    {
        if (!Chat.TryGetConversation(topicId, out var conversation))
        {
            return;
        }

        foreach (var (userId, notificationId) in conversation.NotificationIds)
        {
            // one that cannot be archived stays remembered and is tried again with the next change
            if ((onlyUserId is null || onlyUserId == userId) && Publisher.TryArchive(notificationId))
            {
                _ = Chat.TrySetNotification(topicId, userId, null);
            }
        }
    }

    private void ArchiveOrKeep(IEnumerable<string> notificationIds)
    {
        foreach (var notificationId in notificationIds)
        {
            _ = Publisher.TryArchive(notificationId) ? LeftOver.Remove(notificationId) : LeftOver.Add(notificationId);
        }
    }
}
