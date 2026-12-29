using FSDEV.Common.Logger;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>
/// Deletes the conversations that were missed: the error ended while EMT was down, or ILP refused the delete. It is only created after all
/// errors were read, otherwise an error that is merely not loaded would cost its conversation.
/// </summary>
public sealed class ChatRetention
{
    private const string LOG_PREFIX = $"[{nameof(ChatRetention)}]";

    private readonly ChatService Chat;

    public ChatRetention(ChatService chat)
    {
        Chat = chat;
    }

    /// <summary>Returns the number of deleted conversations.</summary>
    public int RunOnce()
    {
        var obsolete = Chat.GetObsolete();
        var deleted = obsolete.Count(Chat.DeleteConversation);
        if (obsolete.Count > 0)
        {
            Logging.Log(deleted == obsolete.Count ? LogLevel.Info : LogLevel.Warning, $"{LOG_PREFIX} Deleted {deleted} of {obsolete.Count} conversations of ended errors");
        }

        return deleted;
    }
}
