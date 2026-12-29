using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>Deletes the conversation of an error as soon as the error ends (however it ended) or is deleted.</summary>
public sealed class ErrorChatObserver : IErrorObserver
{
    private readonly ChatService Chat;
    private readonly BackgroundQueue Queue;

    public ErrorChatObserver(ChatService chat, BackgroundQueue queue)
    {
        Chat = chat;
        Queue = queue;
    }

    public void OnErrorChanged(ErrorRecord error, ErrorChangeType changeType)
    {
        if (changeType == ErrorChangeType.Deleted || (changeType == ErrorChangeType.Updated && ErrorLifecycle.IsEnded(error.Status)))
        {
            var errorId = error.Id;
            Queue.Enqueue(() => _ = Chat.DeleteConversation(errorId));
        }
    }
}
