using FSDEV.MOD.Emt.Emt.Chat;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>Where the topics come from. Implemented by the integration.</summary>
public interface IChatTopicSource
{
    bool TryGet(Guid topicId, [NotNullWhen(true)] out ChatTopic? topic);

    /// <summary>The open topics of one owner, newest first, also those nobody has written about: the owner starts a conversation from this list.</summary>
    IReadOnlyList<ChatTopic> GetOpenByOwner(Guid userId);
}

/// <summary>Who may take part. Implemented by the integration.</summary>
public interface IChatAccess
{
    /// <summary>May use the chat for the own topics.</summary>
    bool CanAsk(Guid userId);

    /// <summary>May answer in the conversations of everybody and manage the prepared sentences.</summary>
    bool IsAgent(Guid userId);

    IReadOnlyCollection<Guid> GetAskers();

    IReadOnlyCollection<Guid> GetAgents();

    string GetDisplayName(Guid userId);
}

/// <summary>Told after a change was written. An observer must not block; a failing one never undoes the change.</summary>
public interface IChatObserver
{
    void OnMessageAdded(ChatTopic topic, ChatConversation conversation, ChatMessage message);

    void OnRead(Guid topicId, Guid userId);

    /// <param name="topic">null when the topic itself is gone.</param>
    /// <param name="conversation">As it was before; null when nobody had written.</param>
    void OnConversationDeleted(Guid topicId, ChatTopic? topic, ChatConversation? conversation);
}
