using FSDEV.MOD.Emt.Emt.Chat;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>Where the conversations are kept. Every method writes all of its changes or none; false = nothing was written.</summary>
public interface IChatStore
{
    bool TryEnsureRoots();

    /// <summary>Every conversation that can be read; a broken one is skipped.</summary>
    bool TryLoadAll(out List<ChatConversation> conversations);

    /// <summary>Creates the conversation with its first message.</summary>
    bool TryCreate(ChatConversation conversation);

    /// <summary>Writes the last message of the conversation and the read state.</summary>
    bool TryAppend(ChatConversation conversation);

    /// <summary>Writes the read state and the notifications, no message.</summary>
    bool TrySaveState(ChatConversation conversation);

    /// <summary>true also when it is already gone.</summary>
    bool TryDelete(Guid topicId);

    bool TryLoadQuickMessages(out QuickMessageList list);

    bool TrySaveQuickMessages(QuickMessageList list);
}
