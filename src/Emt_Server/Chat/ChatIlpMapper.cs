using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>Maps a conversation to its dictionary on ILP and back.</summary>
internal static class ChatIlpMapper
{
    private const string LOG_PREFIX = $"[{nameof(ChatIlpMapper)}]";

    internal static class Keys
    {
        public const string TOPIC_TYPE = "TopicType";
        public const string CREATED_AT = "CreatedAt";
        public const string LAST_MESSAGE_AT = "LastMessageAt";
        public const string LAST_SEQ = "LastSeq";
        public const string READ_STATE = "ReadState";
        public const string NOTIFICATION_IDS = "NotificationIds";
        public const string MESSAGES = "Messages";
        public const string VERSION = "Version";
        public const string ITEMS = "Items";
    }

    /// <summary>The number of the state that holds the message.</summary>
    public static int GetBlock(int seq) => (seq - 1) / ChatConstants.Limits.MESSAGES_PER_STATE;

    public static DictionaryState<StringState, IBaseState> ToIlpState(string path, ChatConversation conversation)
    {
        var state = new DictionaryState<StringState, IBaseState>(path)
        {
            [new StringState(Keys.TOPIC_TYPE)] = new StringState(conversation.TopicType),
            [new StringState(Keys.CREATED_AT)] = new LongState(conversation.CreatedAt),
            // a nested dictionary gets its key when it is created
            [new StringState(Keys.MESSAGES)] = new DictionaryState<StringState, IBaseState>($"{path}/{Keys.MESSAGES}"),
        };
        ApplyState(state, conversation);
        _ = TryApplyLastMessage(state, conversation);
        return state;
    }

    /// <summary>Everything but the messages; only values that differ are written.</summary>
    public static void ApplyState(DictionaryState<StringState, IBaseState> state, ChatConversation conversation)
    {
        SetIfChanged(state, Keys.LAST_MESSAGE_AT, new LongState(conversation.LastMessageAt));
        SetIfChanged(state, Keys.LAST_SEQ, new IntState(conversation.LastSeq));
        SetIfChanged(state, Keys.READ_STATE, new StringState(ToJson(conversation.ReadState, seq => seq)));
        SetIfChanged(state, Keys.NOTIFICATION_IDS, new StringState(ToJson(conversation.NotificationIds, id => id)));
    }

    /// <summary>Writes the block of the last message.</summary>
    public static bool TryApplyLastMessage(DictionaryState<StringState, IBaseState> state, ChatConversation conversation)
    {
        if (!state.TryGetValue(new StringState(Keys.MESSAGES), out var messagesState) || messagesState is not DictionaryState<StringState, IBaseState> messages)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Conversation {conversation.TopicId} has no dictionary {Keys.MESSAGES}");
            return false;
        }

        var block = GetBlock(conversation.LastSeq);
        var content = new JArray(conversation.Messages.Where(message => GetBlock(message.Seq) == block).Select(message => message.ToJson()));
        SetIfChanged(messages, block.ToString(CultureInfo.InvariantCulture), new StringState(content.ToString(Formatting.None)));
        return true;
    }

    public static bool TryParse(string topicKey, IBaseState state, [NotNullWhen(true)] out ChatConversation? conversation)
    {
        conversation = null;
        try
        {
            if (!Guid.TryParse(topicKey, out var topicId)
                || state is not DictionaryState<StringState, IBaseState> dict
                || !dict.TryGetString(Keys.TOPIC_TYPE, out var topicType)
                || !dict.TryGetLongTolerant(Keys.CREATED_AT, out var createdAt)
                || !dict.TryGetString(Keys.READ_STATE, out var readState)
                || !dict.TryGetString(Keys.NOTIFICATION_IDS, out var notificationIds)
                || !dict.TryGetValue(new StringState(Keys.MESSAGES), out var messagesState)
                || messagesState is not DictionaryState<StringState, IBaseState> blocks)
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Conversation {state.Key} is incomplete, skipped");
                return false;
            }

            var messages = new List<ChatMessage>();
            foreach (var block in blocks.Values)
            {
                if (block is not StringState text)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {block.Key} is no text, conversation skipped");
                    return false;
                }

                foreach (var token in JArray.Parse(text.Value))
                {
                    if (!ChatMessage.TryParse(token, out var message))
                    {
                        Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {block.Key} contains a broken message, conversation skipped");
                        return false;
                    }

                    messages.Add(message);
                }
            }

            conversation = new ChatConversation(
                topicId,
                topicType,
                createdAt,
                [.. messages.OrderBy(message => message.Seq)],
                ParseUsers(readState, token => token.Value<int>()),
                ParseUsers(notificationIds, token => token.Value<string>() ?? string.Empty));
            return true;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Conversation {state.Key} cannot be read, skipped");
            return false;
        }
    }

    public static void SetIfChanged(DictionaryState<StringState, IBaseState> state, string key, IPrimitiveState value)
    {
        var stateKey = new StringState(key);

        // a small number can come back from ILP as another number type; the same value is no change
        if (state.TryGetValue(stateKey, out var existing) && existing is IPrimitiveState primitive
            && string.Equals(Convert.ToString(primitive.GetValue, CultureInfo.InvariantCulture), Convert.ToString(value.GetValue, CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return;
        }

        state[stateKey] = value;
    }

    private static string ToJson<T>(ImmutableDictionary<Guid, T> values, Func<T, JToken> toToken) =>
        new JObject(values.OrderBy(entry => entry.Key).Select(entry => new JProperty(entry.Key.ToString(), toToken(entry.Value)))).ToString(Formatting.None);

    private static ImmutableDictionary<Guid, T> ParseUsers<T>(string json, Func<JToken, T> parse) =>
        JObject.Parse(json).Properties().ToImmutableDictionary(property => Guid.Parse(property.Name), property => parse(property.Value));
}
