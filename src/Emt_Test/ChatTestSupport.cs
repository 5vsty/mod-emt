using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Messages;
using FSDEV.ILP.Intralogistikplattform.SystemState.StateChanges.Changes;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt_Server.Chat;
using FSDEV.MOD.Emt.Emt_Server.Chat.Integration;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>A <see cref="FakeIlp"/> that also applies an accepted change request, so what was written can be read again.</summary>
internal sealed class ApplyingIlp : FakeIlp
{
    public ApplyingIlp()
    {
        Put(new DictionaryState<StringState, IBaseState>("Emt"));
    }

    public override ExecutionResponse SendChangeRequest(ChangeRequest changeRequest)
    {
        lock (States)
        {
            var response = base.SendChangeRequest(changeRequest);
            if (response != ExecutionResponse.SUCCEEDED)
            {
                return response;
            }

            foreach (var change in changeRequest.Changes)
            {
                switch (change)
                {
                    case CreateState create:
                        Set(create.FutureState.Key, create.FutureState is CollectionStateInformation ? new DictionaryState<StringState, IBaseState>(create.FutureState.Key) : create.FutureState.Clone());
                        break;
                    case ChangeState changed:
                        Set(changed.FutureState.Key, changed.FutureState.Clone());
                        break;
                    case DeleteState deleted:
                        Remove(deleted.FormerState.Key);
                        break;
                }
            }

            return response;
        }
    }

    /// <summary>A long with a small value comes back from the real ILP as an int.</summary>
    public void TurnLongsIntoInts(string path)
    {
        var dict = (DictionaryState<StringState, IBaseState>)Resolve(path)!;
        foreach (var (key, value) in dict.ToList())
        {
            if (value is LongState { Value: < int.MaxValue } number)
            {
                _ = dict.Remove(key, out _);
                dict.Add(key, new IntState((int)number.Value));
            }
        }

        _ = dict.GetChanges();
    }

    public void Set(string path, IBaseState state)
    {
        var (parent, name) = Split(path);
        if (parent.ContainsKey(name))
        {
            _ = parent.Remove(name, out _);
        }

        parent.Add(name, state);
        _ = parent.GetChanges();
    }

    private void Remove(string path)
    {
        // a request deletes a dictionary and every child of it, in any order
        if (Resolve(path) is null)
        {
            return;
        }

        var (parent, name) = Split(path);
        _ = parent.Remove(name, out _);
        _ = parent.GetChanges();
    }

    private (DictionaryState<StringState, IBaseState> Parent, StringState Name) Split(string path)
    {
        var index = path.LastIndexOf('/');
        return ((DictionaryState<StringState, IBaseState>)Resolve(path[..index])!, new StringState(path[(index + 1)..]));
    }
}

internal sealed class FakeTopics : IChatTopicSource
{
    public Dictionary<Guid, ChatTopic> All { get; } = [];

    public ChatTopic Add(Guid owner, bool open = true, long createdAt = 0)
    {
        var topic = new ChatTopic(Guid.NewGuid(), "Test", "Title", $"T{All.Count + 1}", "Place", owner, "owner", createdAt, open);
        All[topic.Id] = topic;
        return topic;
    }

    public void Close(Guid topicId) => All[topicId] = All[topicId] with { IsOpen = false };

    public bool TryGet(Guid topicId, [NotNullWhen(true)] out ChatTopic? topic) => All.TryGetValue(topicId, out topic);

    public IReadOnlyList<ChatTopic> GetOpenByOwner(Guid userId) => All.Values.Where(topic => topic.OwnerUserId == userId && topic.IsOpen).ToList();
}

internal sealed class FakeAccess : IChatAccess
{
    public HashSet<Guid> Askers { get; } = [];
    public HashSet<Guid> Agents { get; } = [];

    public bool CanAsk(Guid userId) => Askers.Contains(userId);
    public bool IsAgent(Guid userId) => Agents.Contains(userId);
    public IReadOnlyCollection<Guid> GetAskers() => Askers;
    public IReadOnlyCollection<Guid> GetAgents() => Agents;
    public string GetDisplayName(Guid userId) => $"name-{userId.ToString()[^1]}";
}

internal sealed class RecordingChatObserver : IChatObserver
{
    public List<ChatMessage> Added { get; } = [];
    public List<(Guid TopicId, Guid UserId)> Read { get; } = [];
    public List<Guid> Deleted { get; } = [];

    public void OnMessageAdded(ChatTopic topic, ChatConversation conversation, ChatMessage message)
    {
        lock (Added)
        {
            Added.Add(message);
        }
    }

    public void OnRead(Guid topicId, Guid userId) => Read.Add((topicId, userId));

    public void OnConversationDeleted(Guid topicId, ChatTopic? topic, ChatConversation? conversation) => Deleted.Add(topicId);
}

/// <summary>Runs jobs at once; delayed jobs wait for <see cref="RunDelayed"/>.</summary>
internal sealed class InlineQueue : BackgroundQueue
{
    private readonly List<Action> Delayed = [];

    public InlineQueue() : base(CancellationToken.None)
    {
    }

    public override void Enqueue(Action job) => Run(job);

    public override void EnqueueAfter(TimeSpan delay, Action job) => Delayed.Add(job);

    public void RunDelayed()
    {
        var jobs = Delayed.ToList();
        Delayed.Clear();
        jobs.ForEach(Run);
    }
}

internal sealed class FakeChatPublisher : IChatNotificationPublisher
{
    public Dictionary<string, Guid> Active { get; } = [];
    public int Published { get; private set; }
    public bool Fail { get; set; }

    public bool TryPublish(ChatTopic topic, Guid recipientId, string senderName, [NotNullWhen(true)] out string? notificationId)
    {
        notificationId = Fail ? null : Guid.NewGuid().ToString();
        if (notificationId is null)
        {
            return false;
        }

        Published++;
        Active[notificationId] = recipientId;
        return true;
    }

    public bool TryArchive(string notificationId)
    {
        if (Fail)
        {
            return false;
        }

        _ = Active.Remove(notificationId);
        return true;
    }
}
