using FSDEV.Common.Logger;
using FSDEV.FES.Server.Client;
using FSDEV.MOD.Emt.Emt;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Fields = FSDEV.MOD.Emt.Emt.Chat.ChatConstants.Fields;
using Requests = FSDEV.MOD.Emt.Emt.Chat.ChatConstants.Requests;
using Responses = FSDEV.MOD.Emt.Emt.Chat.ChatConstants.Responses;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>
/// The FES message handler of the chat, registered next to the others: it only reacts to the func…Chat… requests. The services check the
/// access. Without services (the start of the chat failed) every request is answered with Unavailable.
/// </summary>
public sealed class ChatMessageHandler
{
    private const string LOG_PREFIX = ChatConstants.MESSAGE_HANDLER_ID;

    private readonly ChatService? Chat;
    private readonly QuickMessageService? QuickMessages;
    private readonly Dictionary<string, (string Response, Func<Guid, JObject, JToken, JObject> Handle)> Handlers;

    /// <summary>The unavailable mode.</summary>
    public ChatMessageHandler() : this(null, null)
    {
    }

    public ChatMessageHandler(ChatService? chat, QuickMessageService? quickMessages)
    {
        Chat = chat;
        QuickMessages = quickMessages;
        Handlers = new()
        {
            [Requests.GET_CONVERSATIONS] = (Responses.GET_CONVERSATIONS, HandleGetConversations),
            [Requests.GET_MESSAGES] = (Responses.GET_MESSAGES, HandleGetMessages),
            [Requests.SEND_MESSAGE] = (Responses.SEND_MESSAGE, HandleSend),
            [Requests.MARK_READ] = (Responses.MARK_READ, HandleMarkRead),
            [Requests.GET_QUICK_MESSAGES] = (Responses.GET_QUICK_MESSAGES, HandleGetQuickMessages),
            [Requests.SAVE_QUICK_MESSAGES] = (Responses.SAVE_QUICK_MESSAGES, HandleSaveQuickMessages),
        };
    }

    public bool IsAvailable => Chat is not null && QuickMessages is not null;

    public void HandleMessage(in WsMessageContext<EmtSession, EmtWebsocket> messageContext)
    {
        var userId = messageContext.session.UserGuid;
        foreach (var messageToken in messageContext.IncomingMessage)
        {
            if (messageToken is not JObject message
                || message[Constants.Frontend.ID] is not { Type: JTokenType.String } id
                || id.Value<string>() != Constants.Frontend.EMT_GUID)
            {
                continue;
            }

            foreach (var (requestKey, (responseKey, handle)) in Handlers)
            {
                if (message.TryGetValue(requestKey, out var token))
                {
                    messageContext.AddResponse([Handle(userId, message, token, requestKey, responseKey, handle)]);
                    break;
                }
            }
        }
    }

    private JObject Handle(Guid userId, JObject message, JToken token, string requestKey, string responseKey, Func<Guid, JObject, JToken, JObject> handle)
    {
        try
        {
            return IsAvailable ? handle(userId, message, token) : CreateFailure(responseKey, token, Reasons.UNAVAILABLE);
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} {requestKey} of user {userId} failed");
            return CreateFailure(responseKey, token, Reasons.INTERNAL);
        }
    }

    private JObject HandleGetConversations(Guid userId, JObject message, JToken token)
    {
        if (!TryGetInt(message, Fields.SKIP, true, out var skip))
        {
            return CreateInvalidPayload(Responses.GET_CONVERSATIONS, token, Fields.SKIP);
        }

        var result = Chat!.GetConversations(userId, skip ?? 0);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET_CONVERSATIONS, token, result);
        }

        var response = CreateResponse(Responses.GET_CONVERSATIONS, token, true);
        response["Conversations"] = new JArray(result.Value!.Entries.Select(entry => new JObject
        {
            [Fields.TOPIC] = entry.Topic.ToJson(),
            ["Side"] = entry.Side.ToString(),
            ["LastMessage"] = entry.Conversation is null ? JValue.CreateNull() : entry.Conversation.Messages[^1].ToJson(),
            ["Unread"] = entry.Unread,
        }));
        response["UserId"] = userId.ToString();
        response[Fields.HAS_MORE] = result.Value.HasMore;
        response[Fields.TOTAL_UNREAD] = result.Value.TotalUnread;
        return response;
    }

    private JObject HandleGetMessages(Guid userId, JObject message, JToken token)
    {
        if (!message.TryGetGuid(Fields.TOPIC_ID, out var topicId, out _))
        {
            return CreateInvalidPayload(Responses.GET_MESSAGES, token, Fields.TOPIC_ID);
        }

        if (!TryGetInt(message, Fields.BEFORE_SEQ, true, out var beforeSeq))
        {
            return CreateInvalidPayload(Responses.GET_MESSAGES, token, Fields.BEFORE_SEQ);
        }

        var result = Chat!.GetMessages(userId, topicId, beforeSeq);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET_MESSAGES, token, result);
        }

        var response = CreateResponse(Responses.GET_MESSAGES, token, true);
        response[Fields.TOPIC] = result.Value!.Topic.ToJson();
        response["Side"] = result.Value.Side.ToString();
        response["UserId"] = userId.ToString();
        response["Messages"] = new JArray(result.Value.Messages.Select(entry => entry.ToJson()));
        response[Fields.HAS_MORE] = result.Value.HasMore;
        response["ReadSeq"] = result.Value.ReadSeq;
        response["CanSend"] = result.Value.CanSend;
        return response;
    }

    private JObject HandleSend(Guid userId, JObject message, JToken token)
    {
        if (!message.TryGetGuid(Fields.TOPIC_ID, out var topicId, out _))
        {
            return CreateInvalidPayload(Responses.SEND_MESSAGE, token, Fields.TOPIC_ID);
        }

        if (!message.TryGetGuid(Fields.CLIENT_MESSAGE_ID, out var clientMessageId, out _) || clientMessageId == Guid.Empty)
        {
            return CreateInvalidPayload(Responses.SEND_MESSAGE, token, Fields.CLIENT_MESSAGE_ID);
        }

        if (message[Fields.TEXT] is not { Type: JTokenType.String } text)
        {
            return CreateInvalidPayload(Responses.SEND_MESSAGE, token, Fields.TEXT);
        }

        var result = Chat!.Send(userId, topicId, clientMessageId, text.Value<string>());
        if (!result.Successful)
        {
            return CreateFailure(Responses.SEND_MESSAGE, token, result);
        }

        var response = CreateResponse(Responses.SEND_MESSAGE, token, true);
        response[Fields.MESSAGE] = result.Value!.Message.ToJson();
        response["Duplicate"] = result.Value.Duplicate;
        return response;
    }

    private JObject HandleMarkRead(Guid userId, JObject message, JToken token)
    {
        if (!message.TryGetGuid(Fields.TOPIC_ID, out var topicId, out _))
        {
            return CreateInvalidPayload(Responses.MARK_READ, token, Fields.TOPIC_ID);
        }

        if (!TryGetInt(message, Fields.SEQ, false, out var seq))
        {
            return CreateInvalidPayload(Responses.MARK_READ, token, Fields.SEQ);
        }

        var result = Chat!.MarkRead(userId, topicId, seq!.Value);
        if (!result.Successful)
        {
            return CreateFailure(Responses.MARK_READ, token, result);
        }

        var response = CreateResponse(Responses.MARK_READ, token, true);
        response[Fields.TOTAL_UNREAD] = result.Value;
        return response;
    }

    private JObject HandleGetQuickMessages(Guid userId, JObject message, JToken token) =>
        CreateQuickMessagesResponse(Responses.GET_QUICK_MESSAGES, token, QuickMessages!.Get(userId));

    private JObject HandleSaveQuickMessages(Guid userId, JObject message, JToken token)
    {
        if (!QuickMessage.TryParseList(message[Fields.ITEMS], out var items))
        {
            return CreateInvalidPayload(Responses.SAVE_QUICK_MESSAGES, token, Fields.ITEMS);
        }

        if (!TryGetInt(message, Fields.EXPECTED_VERSION, false, out var expectedVersion))
        {
            return CreateInvalidPayload(Responses.SAVE_QUICK_MESSAGES, token, Fields.EXPECTED_VERSION);
        }

        return CreateQuickMessagesResponse(Responses.SAVE_QUICK_MESSAGES, token, QuickMessages!.Save(userId, items, expectedVersion!.Value));
    }

    /// <summary>A conflict carries the current list too, so the page can go on with it.</summary>
    private static JObject CreateQuickMessagesResponse(string responseKey, JToken token, OperationResult<QuickMessageList> result)
    {
        var response = result.Successful ? CreateResponse(responseKey, token, true) : CreateFailure(responseKey, token, result);
        if (result.Value is not null)
        {
            response[Fields.ITEMS] = new JArray(result.Value.Items.Select(item => item.ToJson()));
            response[Fields.VERSION] = result.Value.Version;
        }

        return response;
    }

    /// <summary>A whole number that is not negative; null when it is optional and missing.</summary>
    private static bool TryGetInt(JObject message, string field, bool optional, out int? value)
    {
        value = null;
        if (!message.TryGetValue(field, out var token) || token.Type == JTokenType.Null)
        {
            return optional;
        }

        if (token.Type != JTokenType.Integer || token.ToObject<System.Numerics.BigInteger>() is var number && (number < 0 || number > int.MaxValue))
        {
            return false;
        }

        value = token.Value<int>();
        return true;
    }

    private static JObject CreateResponse(string responseKey, JToken token, bool successful) => new()
    {
        [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
        [responseKey] = token.DeepClone(),
        ["Successful"] = successful,
    };

    private static JObject CreateFailure(string responseKey, JToken token, string reason)
    {
        var response = CreateResponse(responseKey, token, false);
        response["Reason"] = reason;
        return response;
    }

    private static JObject CreateFailure<T>(string responseKey, JToken token, OperationResult<T> result)
    {
        var response = CreateFailure(responseKey, token, result.Reason ?? Reasons.INTERNAL);
        if (result.ValidationErrors.Count > 0)
        {
            response["ValidationErrors"] = new JArray(result.ValidationErrors.Select(error => error.ToJson()));
        }

        return response;
    }

    private static JObject CreateInvalidPayload(string responseKey, JToken token, string field)
    {
        var response = CreateFailure(responseKey, token, Reasons.VALIDATION_FAILED);
        response["ValidationErrors"] = new JArray(new ValidationError(field, ValidationKeys.INVALID).ToJson());
        return response;
    }
}
