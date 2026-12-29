using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.Messages;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>
/// Keeps every conversation as one dictionary at &lt;root&gt;/Conversations/&lt;TopicId&gt; with its messages in blocks of 50 (one text state each).
/// All changes of one operation are sent in a single ChangeRequest, which ILP accepts or rejects as a whole.
/// </summary>
public sealed class IlpChatStore : IChatStore
{
    private const string LOG_PREFIX = $"[{nameof(IlpChatStore)}]";

    private readonly IClientController Ilp;
    private readonly string Root;
    private readonly string ConversationsPath;
    private readonly string QuickMessagesPath;

    /// <param name="root">e.g. "Module/Chat"; the parent of it must exist.</param>
    public IlpChatStore(IClientController ilp, string root)
    {
        Ilp = ilp;
        Root = root;
        ConversationsPath = $"{root}/Conversations";
        QuickMessagesPath = $"{root}/QuickMessages";
    }

    private string PathOf(Guid topicId) => $"{ConversationsPath}/{topicId}";

    public bool TryEnsureRoots()
    {
        var changeRequest = new ChangeRequest(Ilp);
        var missing = 0;
        foreach (var path in new[] { Root, ConversationsPath })
        {
            if (Ilp.TryGetState(path, out var existing))
            {
                if (existing is not DictionaryState<StringState, IBaseState>)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {path} exists but is not a dictState");
                    return false;
                }

                continue;
            }

            changeRequest.CreateState(new DictionaryState<StringState, IBaseState>(path));
            missing++;
        }

        return missing == 0 || Send(changeRequest, "create the chat base states");
    }

    public bool TryLoadAll(out List<ChatConversation> conversations)
    {
        conversations = [];
        if (!Ilp.TryGetState(ConversationsPath, out var state) || state is not DictionaryState<StringState, IBaseState> root)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {ConversationsPath} not found or not a dictState");
            return false;
        }

        foreach (var (key, conversationState) in root)
        {
            if (ChatIlpMapper.TryParse(key.Value, conversationState, out var conversation))
            {
                conversations.Add(conversation);
            }
        }

        return true;
    }

    public bool TryCreate(ChatConversation conversation)
    {
        var changeRequest = new ChangeRequest(Ilp);

        // what is there although the service does not know it could not be read at the start: a broken conversation is replaced
        if (Ilp.TryGetState(PathOf(conversation.TopicId), out _))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The unreadable conversation {conversation.TopicId} is replaced");
            if (!TryDelete(conversation.TopicId))
            {
                return false;
            }
        }

        changeRequest.CreateState(ChatIlpMapper.ToIlpState(PathOf(conversation.TopicId), conversation));
        return Send(changeRequest, $"create conversation {conversation.TopicId}");
    }

    public bool TryAppend(ChatConversation conversation) => TryChange(conversation, state =>
    {
        ChatIlpMapper.ApplyState(state, conversation);
        return ChatIlpMapper.TryApplyLastMessage(state, conversation);
    });

    public bool TrySaveState(ChatConversation conversation) => TryChange(conversation, state =>
    {
        ChatIlpMapper.ApplyState(state, conversation);
        return true;
    });

    public bool TryDelete(Guid topicId)
    {
        if (!Ilp.TryGetState(PathOf(topicId), out var state))
        {
            return true;
        }

        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.DeleteState(state);
        return Send(changeRequest, $"delete conversation {topicId}");
    }

    public bool TryLoadQuickMessages(out QuickMessageList list)
    {
        list = QuickMessageList.Empty;
        if (!Ilp.TryGetState(QuickMessagesPath, out var state))
        {
            return true;
        }

        try
        {
            if (state is DictionaryState<StringState, IBaseState> dict
                && dict.TryGetLongTolerant(ChatIlpMapper.Keys.VERSION, out var version)
                && dict.TryGetString(ChatIlpMapper.Keys.ITEMS, out var json)
                && QuickMessage.TryParseList(JToken.Parse(json), out var items))
            {
                list = new QuickMessageList(items, version);
                return true;
            }
        }
        catch (JsonException exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} {QuickMessagesPath} is no JSON");
        }

        Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {QuickMessagesPath} cannot be read");
        return false;
    }

    public bool TrySaveQuickMessages(QuickMessageList list)
    {
        var json = new JArray(list.Items.Select(item => item.ToJson())).ToString(Formatting.None);
        var changeRequest = new ChangeRequest(Ilp);
        if (Ilp.TryGetState(QuickMessagesPath, out var state) && state is DictionaryState<StringState, IBaseState> dict)
        {
            ChatIlpMapper.SetIfChanged(dict, ChatIlpMapper.Keys.VERSION, new LongState(list.Version));
            ChatIlpMapper.SetIfChanged(dict, ChatIlpMapper.Keys.ITEMS, new StringState(json));
            changeRequest.ChangeState(dict);
        }
        else
        {
            changeRequest.CreateState(new DictionaryState<StringState, IBaseState>(QuickMessagesPath)
            {
                [new StringState(ChatIlpMapper.Keys.VERSION)] = new LongState(list.Version),
                [new StringState(ChatIlpMapper.Keys.ITEMS)] = new StringState(json),
            });
        }

        return Send(changeRequest, "save the quick messages");
    }

    private bool TryChange(ChatConversation conversation, Func<DictionaryState<StringState, IBaseState>, bool> apply)
    {
        if (!Ilp.TryGetState(PathOf(conversation.TopicId), out var state) || state is not DictionaryState<StringState, IBaseState> dict)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Conversation {conversation.TopicId} not found on ilp");
            return false;
        }

        if (!apply(dict))
        {
            return false;
        }

        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.ChangeState(dict);
        return Send(changeRequest, $"change conversation {conversation.TopicId}");
    }

    private bool Send(ChangeRequest changeRequest, string description)
    {
        var result = Ilp.SendChangeRequest(changeRequest);
        if (result != ExecutionResponse.SUCCEEDED)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot {description} on ilp: {result}");
            return false;
        }

        return true;
    }
}
