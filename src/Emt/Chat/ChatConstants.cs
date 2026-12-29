namespace FSDEV.MOD.Emt.Emt.Chat;

/// <summary>Names, limits and refusals of the chat contract. The core of the chat only knows topics; what a topic stands for is decided by the integration.</summary>
public static class ChatConstants
{
    public const string MESSAGE_HANDLER_ID = "[ChatMessageHandler]";

    public static class Config
    {
        public const string CHAT = "Chat";
        public const string ENABLED = "Enabled";
    }

    public static class Requests
    {
        public const string GET_CONVERSATIONS = "funcGetChatConversations";
        public const string GET_MESSAGES = "funcGetChatMessages";
        public const string SEND_MESSAGE = "funcSendChatMessage";
        public const string MARK_READ = "funcMarkChatRead";
        public const string GET_QUICK_MESSAGES = "funcGetChatQuickMessages";
        public const string SAVE_QUICK_MESSAGES = "funcSaveChatQuickMessages";
    }

    public static class Responses
    {
        public const string GET_CONVERSATIONS = "funcResponseGetChatConversations";
        public const string GET_MESSAGES = "funcResponseGetChatMessages";
        public const string SEND_MESSAGE = "funcResponseSendChatMessage";
        public const string MARK_READ = "funcResponseMarkChatRead";
        public const string GET_QUICK_MESSAGES = "funcResponseGetChatQuickMessages";
        public const string SAVE_QUICK_MESSAGES = "funcResponseSaveChatQuickMessages";
    }

    public static class Push
    {
        public const string MESSAGE_ADDED = "funcChatMessageAdded";
        public const string CONVERSATION_CHANGED = "funcChatConversationChanged";
        public const string QUICK_MESSAGES_CHANGED = "funcChatQuickMessagesChanged";
        /// <summary>Asks the pages of one user to open a conversation (the button of a notification).</summary>
        public const string OPEN_CHAT = "funcOpenChat";
    }

    public static class ChangeTypes
    {
        public const string READ = "Read";
        public const string DELETED = "Deleted";
    }

    public static class Fields
    {
        public const string TOPIC_ID = "TopicId";
        public const string CLIENT_MESSAGE_ID = "ClientMessageId";
        public const string TEXT = "Text";
        public const string SEQ = "Seq";
        public const string BEFORE_SEQ = "BeforeSeq";
        public const string SKIP = "Skip";
        public const string ITEMS = "Items";
        public const string VERSION = "Version";
        public const string EXPECTED_VERSION = "ExpectedVersion";
        public const string CHANGE_TYPE = "ChangeType";
        public const string TOTAL_UNREAD = "TotalUnread";
        public const string TOPIC = "Topic";
        public const string MESSAGE = "Message";
        public const string HAS_MORE = "HasMore";
    }

    /// <summary>Refusals next to the ones of <see cref="Domain.Reasons"/>.</summary>
    public static class Reasons
    {
        public const string TOPIC_CLOSED = "TopicClosed";
        public const string LIMIT_REACHED = "LimitReached";
    }

    public static class ValidationKeys
    {
        public const string DUPLICATE = "CHAT_VALIDATION_DUPLICATE";
        public const string TOO_MANY = "CHAT_VALIDATION_TOO_MANY";
    }

    public static class Limits
    {
        public const int MAX_MESSAGE_LENGTH = 1000;
        public const int MAX_MESSAGES_PER_CONVERSATION = 500;
        /// <summary>One state on ILP holds this many messages: one state for each message would be too many states, one state for all would be rewritten as a whole.</summary>
        public const int MESSAGES_PER_STATE = 50;
        public const int MESSAGE_PAGE_SIZE = 50;
        public const int CONVERSATION_PAGE_SIZE = 50;
        public const int MAX_QUICK_MESSAGE_LENGTH = 200;
        public const int MAX_QUICK_MESSAGES = 40;
    }
}
