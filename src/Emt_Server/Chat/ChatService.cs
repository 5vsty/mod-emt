using FSDEV.Common.Logger;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <param name="Conversation">null = nobody has written yet.</param>
public sealed record ChatListEntry(ChatTopic Topic, ChatSide Side, ChatConversation? Conversation, int Unread);

public sealed record ChatListPage(IReadOnlyList<ChatListEntry> Entries, bool HasMore, int TotalUnread);

public sealed record ChatMessagePage(ChatTopic Topic, ChatSide Side, IReadOnlyList<ChatMessage> Messages, bool HasMore, int ReadSeq, bool CanSend);

public sealed record ChatSendResult(ChatMessage Message, bool Duplicate);

/// <summary>
/// The rules of the chat. The user always comes from the session, every operation checks the access itself, and a change is only taken
/// over (and told to the observers) after it was written.
/// </summary>
public sealed class ChatService
{
    private const string LOG_PREFIX = $"[{nameof(ChatService)}]";

    private readonly IChatStore Store;
    private readonly IChatTopicSource Topics;
    private readonly IChatAccess Access;
    private readonly IClock Clock;
    private readonly List<IChatObserver> Observers = [];
    private readonly ConcurrentDictionary<Guid, ChatConversation> Conversations = new();
    private readonly ConcurrentDictionary<Guid, object> TopicLocks = new();

    public ChatService(IChatStore store, IChatTopicSource topics, IChatAccess access, IClock clock)
    {
        Store = store;
        Topics = topics;
        Access = access;
        Clock = clock;
    }

    public int Count => Conversations.Count;

    public void AddObserver(IChatObserver observer) => Observers.Add(observer);

    public bool TryLoad()
    {
        if (!Store.TryLoadAll(out var loaded))
        {
            return false;
        }

        Conversations.Clear();
        foreach (var conversation in loaded)
        {
            Conversations[conversation.TopicId] = conversation;
        }

        return true;
    }

    /// <summary>The open topics of the user: the own ones (also without a message) and, for somebody who answers, every conversation. The newest first: by the last message, without one by the start of the topic.</summary>
    public OperationResult<ChatListPage> GetConversations(Guid userId, int skip)
    {
        var canAsk = Access.CanAsk(userId);
        var isAgent = Access.IsAgent(userId);
        if (!canAsk && !isAgent)
        {
            return OperationResult<ChatListPage>.Fail(Reasons.FORBIDDEN);
        }

        var entries = GetEntries(userId, canAsk, isAgent);
        var ordered = entries
            .OrderByDescending(entry => Math.Max(entry.Conversation?.LastMessageAt ?? 0, entry.Topic.CreatedAt))
            .Skip(Math.Max(0, skip))
            .Take(ChatConstants.Limits.CONVERSATION_PAGE_SIZE)
            .ToList();
        return OperationResult<ChatListPage>.Ok(new ChatListPage(ordered, Math.Max(0, skip) + ordered.Count < entries.Count, entries.Sum(entry => entry.Unread)));
    }

    /// <param name="beforeSeq">Only older messages than this one; null = the newest ones.</param>
    public OperationResult<ChatMessagePage> GetMessages(Guid userId, Guid topicId, int? beforeSeq)
    {
        if (!TryEnter(userId, topicId, out var topic, out var side, out var refusal))
        {
            return OperationResult<ChatMessagePage>.Fail(refusal);
        }

        var conversation = Conversations.GetValueOrDefault(topicId);
        var older = (conversation?.Messages ?? []).Where(message => beforeSeq is null || message.Seq < beforeSeq).ToList();
        var page = older.TakeLast(ChatConstants.Limits.MESSAGE_PAGE_SIZE).ToList();
        var canSend = (conversation?.LastSeq ?? 0) < ChatConstants.Limits.MAX_MESSAGES_PER_CONVERSATION;
        return OperationResult<ChatMessagePage>.Ok(new ChatMessagePage(topic, side, page, older.Count > page.Count, conversation?.GetReadSeq(userId) ?? 0, canSend));
    }

    public OperationResult<ChatSendResult> Send(Guid userId, Guid topicId, Guid clientMessageId, string? text)
    {
        // the access comes first: a refused user learns nothing about the text rules or the conversation
        if (!TryEnter(userId, topicId, out _, out _, out var refusal))
        {
            return OperationResult<ChatSendResult>.Fail(refusal);
        }

        var normalized = ChatValidator.Normalize(text);
        var errors = ChatValidator.ValidateMessage(normalized);
        if (errors.Count > 0)
        {
            return OperationResult<ChatSendResult>.Invalid(errors);
        }

        ChatTopic? topic;
        ChatConversation updated;
        ChatMessage message;
        lock (GetLock(topicId))
        {
            // looked at again under the lock: the topic can have been closed and its conversation deleted meanwhile
            if (!TryEnter(userId, topicId, out topic, out var side, out refusal))
            {
                return OperationResult<ChatSendResult>.Fail(refusal);
            }

            var known = Conversations.TryGetValue(topicId, out var existing);
            var current = existing ?? ChatConversation.Create(topic, Clock.UtcNowMs);
            if (current.Messages.Find(sent => sent.Id == clientMessageId && sent.UserId == userId) is { } duplicate)
            {
                return OperationResult<ChatSendResult>.Ok(new ChatSendResult(duplicate, true));
            }

            if (current.LastSeq >= ChatConstants.Limits.MAX_MESSAGES_PER_CONVERSATION)
            {
                return OperationResult<ChatSendResult>.Fail(ChatConstants.Reasons.LIMIT_REACHED);
            }

            message = new ChatMessage(current.LastSeq + 1, clientMessageId, userId, Access.GetDisplayName(userId), side, Clock.UtcNowMs, normalized);
            updated = current.Add(message);
            if (!(known ? Store.TryAppend(updated) : Store.TryCreate(updated)))
            {
                return OperationResult<ChatSendResult>.Fail(Reasons.UNAVAILABLE);
            }

            Conversations[topicId] = updated;
        }

        Notify(observer => observer.OnMessageAdded(topic, updated, message));
        return OperationResult<ChatSendResult>.Ok(new ChatSendResult(message, false));
    }

    /// <summary>The user has seen everything up to <paramref name="seq"/>; it never goes back. The value is the new number of all unread messages of the user.</summary>
    public OperationResult<int> MarkRead(Guid userId, Guid topicId, int seq)
    {
        var changed = false;
        lock (GetLock(topicId))
        {
            if (!TryEnter(userId, topicId, out _, out _, out var refusal))
            {
                return OperationResult<int>.Fail(refusal);
            }

            if (Conversations.TryGetValue(topicId, out var current))
            {
                var seen = Math.Min(seq, current.LastSeq);
                if (seen > current.GetReadSeq(userId))
                {
                    var updated = current with { ReadState = current.ReadState.SetItem(userId, seen) };
                    if (!Store.TrySaveState(updated))
                    {
                        return OperationResult<int>.Fail(Reasons.UNAVAILABLE);
                    }

                    Conversations[topicId] = updated;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Notify(observer => observer.OnRead(topicId, userId));
        }

        return OperationResult<int>.Ok(GetEntries(userId, Access.CanAsk(userId), Access.IsAgent(userId)).Sum(entry => entry.Unread));
    }

    /// <summary>
    /// Removes the conversation for everybody. false = it could not be deleted and is still there (nobody can open it, the topic is closed);
    /// call it again later.
    /// </summary>
    public bool DeleteConversation(Guid topicId)
    {
        ChatConversation? removed;
        lock (GetLock(topicId))
        {
            if (Conversations.TryGetValue(topicId, out removed))
            {
                if (!Store.TryDelete(topicId))
                {
                    return false;
                }

                _ = Conversations.TryRemove(topicId, out _);
            }
        }

        var topic = Topics.TryGet(topicId, out var found) ? found : null;
        Notify(observer => observer.OnConversationDeleted(topicId, topic, removed));
        return true;
    }

    /// <summary>The conversations whose topic is closed or gone.</summary>
    public IReadOnlyList<Guid> GetObsolete() => Conversations.Keys.Where(topicId => !Topics.TryGet(topicId, out var topic) || !topic.IsOpen).ToList();

    /// <summary>The unread messages of one user in one conversation; 0 without access.</summary>
    public int GetUnread(Guid userId, Guid topicId) =>
        Conversations.TryGetValue(topicId, out var conversation) && TryEnter(userId, topicId, out _, out var side, out _) ? conversation.CountUnread(userId, side) : 0;

    public bool TryGetConversation(Guid topicId, [NotNullWhen(true)] out ChatConversation? conversation) => Conversations.TryGetValue(topicId, out conversation);

    /// <summary>Remembers the active notification of a user (null = none). No change of the conversation for anybody, so no observer is told.</summary>
    public bool TrySetNotification(Guid topicId, Guid userId, string? notificationId)
    {
        lock (GetLock(topicId))
        {
            if (!Conversations.TryGetValue(topicId, out var current))
            {
                return false;
            }

            var updated = current with { NotificationIds = notificationId is null ? current.NotificationIds.Remove(userId) : current.NotificationIds.SetItem(userId, notificationId) };
            if (!Store.TrySaveState(updated))
            {
                return false;
            }

            Conversations[topicId] = updated;
            return true;
        }
    }

    private object GetLock(Guid topicId) => TopicLocks.GetOrAdd(topicId, _ => new object());

    private List<ChatListEntry> GetEntries(Guid userId, bool canAsk, bool isAgent)
    {
        var entries = new List<ChatListEntry>();
        var own = new HashSet<Guid>();
        if (canAsk)
        {
            foreach (var topic in Topics.GetOpenByOwner(userId))
            {
                _ = own.Add(topic.Id);
                var conversation = Conversations.GetValueOrDefault(topic.Id);
                entries.Add(new ChatListEntry(topic, ChatSide.Owner, conversation, conversation?.CountUnread(userId, ChatSide.Owner) ?? 0));
            }
        }

        if (isAgent)
        {
            foreach (var conversation in Conversations.Values)
            {
                if (!own.Contains(conversation.TopicId) && Topics.TryGet(conversation.TopicId, out var topic) && topic.IsOpen)
                {
                    var side = canAsk && topic.OwnerUserId == userId ? ChatSide.Owner : ChatSide.Agent;
                    entries.Add(new ChatListEntry(topic, side, conversation, conversation.CountUnread(userId, side)));
                }
            }
        }

        return entries;
    }

    /// <summary>The one place that decides whether a user may enter a conversation, and on which side.</summary>
    private bool TryEnter(Guid userId, Guid topicId, [NotNullWhen(true)] out ChatTopic? topic, out ChatSide side, [NotNullWhen(false)] out string? refusal)
    {
        topic = null;
        side = ChatSide.Agent;
        refusal = null;

        var canAsk = Access.CanAsk(userId);
        var isAgent = Access.IsAgent(userId);
        if (!canAsk && !isAgent)
        {
            refusal = Reasons.FORBIDDEN;
            return false;
        }

        if (!Topics.TryGet(topicId, out var found))
        {
            refusal = Reasons.NOT_FOUND;
            return false;
        }

        if (canAsk && found.OwnerUserId == userId)
        {
            side = ChatSide.Owner;
        }
        else if (!isAgent)
        {
            refusal = Reasons.FORBIDDEN;
            return false;
        }

        if (!found.IsOpen)
        {
            refusal = ChatConstants.Reasons.TOPIC_CLOSED;
            return false;
        }

        topic = found;
        return true;
    }

    private void Notify(Action<IChatObserver> tell)
    {
        foreach (var observer in Observers)
        {
            try
            {
                tell(observer);
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Observer {observer.GetType().Name} failed");
            }
        }
    }
}
