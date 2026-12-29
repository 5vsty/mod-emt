using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>Pushes the changes to the people of a conversation. Who that is, is looked up for every push, so a lost permission ends the pushes at once.</summary>
public sealed class ChatPushService : IChatObserver
{
    private readonly IPushSender Sender;
    private readonly IChatAccess Access;

    public ChatPushService(IPushSender sender, IChatAccess access)
    {
        Sender = sender;
        Access = access;
    }

    public void OnMessageAdded(ChatTopic topic, ChatConversation conversation, ChatMessage message) => Send(GetParticipants(topic), new JObject
    {
        [ChatConstants.Push.MESSAGE_ADDED] = topic.Id.ToString(),
        [ChatConstants.Fields.TOPIC] = topic.ToJson(),
        [ChatConstants.Fields.MESSAGE] = message.ToJson(),
    });

    /// <summary>Only the reader: the other pages of the same user show the message as read too.</summary>
    public void OnRead(Guid topicId, Guid userId) => Send([userId], CreateChanged(topicId, ChatConstants.ChangeTypes.READ));

    public void OnConversationDeleted(Guid topicId, ChatTopic? topic, ChatConversation? conversation) =>
        Send(topic is null ? Access.GetAgents() : GetParticipants(topic), CreateChanged(topicId, ChatConstants.ChangeTypes.DELETED));

    public void SendQuickMessagesChanged(long version) =>
        Send(Access.GetAgents().Union(Access.GetAskers()).ToList(), new JObject { [ChatConstants.Push.QUICK_MESSAGES_CHANGED] = version, [ChatConstants.Fields.VERSION] = version });

    /// <summary>The page asks for the messages like for every other conversation, so the access is checked there.</summary>
    public void SendOpenChat(Guid userId, Guid topicId) => Send([userId], new JObject
    {
        [ChatConstants.Push.OPEN_CHAT] = topicId.ToString(),
        [ChatConstants.Fields.TOPIC_ID] = topicId.ToString(),
    });

    private static JObject CreateChanged(Guid topicId, string changeType) => new()
    {
        [ChatConstants.Push.CONVERSATION_CHANGED] = topicId.ToString(),
        [ChatConstants.Fields.TOPIC_ID] = topicId.ToString(),
        [ChatConstants.Fields.CHANGE_TYPE] = changeType,
    };

    private HashSet<Guid> GetParticipants(ChatTopic topic)
    {
        var participants = Access.GetAgents().ToHashSet();
        if (Access.CanAsk(topic.OwnerUserId))
        {
            _ = participants.Add(topic.OwnerUserId);
        }

        return participants;
    }

    private void Send(IReadOnlyCollection<Guid> userIds, JObject message)
    {
        if (userIds.Count == 0)
        {
            return;
        }

        message[Constants.Frontend.ID] = Constants.Frontend.EMT_GUID;
        Sender.SendToUsers(userIds, new JArray { message });
    }
}
