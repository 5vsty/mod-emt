using System.Collections.Immutable;

namespace FSDEV.MOD.Emt.Emt.Chat;

/// <summary>
/// All messages about one topic, who has read how far and the active notifications. Immutable: a change makes a new one,
/// so a reader never sees half of a change and nothing is taken over before it was written.
/// </summary>
public sealed record ChatConversation(Guid TopicId, string TopicType, long CreatedAt, ImmutableList<ChatMessage> Messages, ImmutableDictionary<Guid, int> ReadState, ImmutableDictionary<Guid, string> NotificationIds)
{
    public int LastSeq => Messages.IsEmpty ? 0 : Messages[^1].Seq;
    public long LastMessageAt => Messages.IsEmpty ? 0 : Messages[^1].At;

    public static ChatConversation Create(ChatTopic topic, long now) =>
        new(topic.Id, topic.Type, now, [], ImmutableDictionary<Guid, int>.Empty, ImmutableDictionary<Guid, string>.Empty);

    /// <summary>Adds the message; the sender has read everything up to it.</summary>
    public ChatConversation Add(ChatMessage message) => this with { Messages = Messages.Add(message), ReadState = ReadState.SetItem(message.UserId, message.Seq) };

    public int GetReadSeq(Guid userId) => ReadState.GetValueOrDefault(userId);

    /// <summary>
    /// The messages of the other side the user has not seen. For the answering side a reply of anybody counts as seen by all of them,
    /// so one answer clears the conversation for the whole team.
    /// </summary>
    public int CountUnread(Guid userId, ChatSide side)
    {
        var seen = GetReadSeq(userId);
        if (side == ChatSide.Agent)
        {
            seen = Math.Max(seen, Messages.FindLast(message => message.Side == ChatSide.Agent)?.Seq ?? 0);
        }

        return Messages.Count(message => message.Side != side && message.Seq > seen);
    }
}
