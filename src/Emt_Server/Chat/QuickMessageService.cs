using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;

namespace FSDEV.MOD.Emt.Emt_Server.Chat;

/// <summary>The prepared sentences. Everybody of the chat reads them, only the answering side changes them.</summary>
public sealed class QuickMessageService
{
    private readonly IChatStore Store;
    private readonly IChatAccess Access;
    private readonly object SaveLock = new();
    private volatile QuickMessageList Current = QuickMessageList.Empty;

    public QuickMessageService(IChatStore store, IChatAccess access)
    {
        Store = store;
        Access = access;
    }

    /// <summary>Called with the new version after a save.</summary>
    public Action<long>? Changed { get; set; }

    public bool TryLoad()
    {
        if (!Store.TryLoadQuickMessages(out var list))
        {
            return false;
        }

        Current = list;
        return true;
    }

    /// <summary>The same list for both sides of a conversation.</summary>
    public OperationResult<QuickMessageList> Get(Guid userId)
    {
        return Access.IsAgent(userId) || Access.CanAsk(userId)
            ? OperationResult<QuickMessageList>.Ok(Current)
            : OperationResult<QuickMessageList>.Fail(Reasons.FORBIDDEN);
    }

    /// <summary>Replaces the whole list (its order is the order of the sentences). A list that somebody else changed meanwhile is refused with the current one.</summary>
    public OperationResult<QuickMessageList> Save(Guid userId, IReadOnlyList<QuickMessage> items, long expectedVersion)
    {
        if (!Access.IsAgent(userId))
        {
            return OperationResult<QuickMessageList>.Fail(Reasons.FORBIDDEN);
        }

        var normalized = items.Select(item => item with { Text = ChatValidator.Normalize(item.Text) }).ToList();
        var errors = ChatValidator.ValidateQuickMessages(normalized, Current.Items);
        if (errors.Count > 0)
        {
            return OperationResult<QuickMessageList>.Invalid(errors);
        }

        QuickMessageList saved;
        lock (SaveLock)
        {
            if (Current.Version != expectedVersion)
            {
                return OperationResult<QuickMessageList>.Conflicted(null, Current);
            }

            saved = new QuickMessageList(normalized, Current.Version + 1);
            if (!Store.TrySaveQuickMessages(saved))
            {
                return OperationResult<QuickMessageList>.Fail(Reasons.UNAVAILABLE);
            }

            Current = saved;
        }

        Changed?.Invoke(saved.Version);
        return OperationResult<QuickMessageList>.Ok(saved);
    }
}
