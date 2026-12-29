using FSDEV.MOD.Emt.Emt_Server.Security;
using Permissions = FSDEV.MOD.Emt.Emt.Constants.Permissions;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>Who reports errors asks, who manages errors answers; the chat has no permission of its own.</summary>
public sealed class EmtChatAccess : IChatAccess
{
    private readonly EmtPermissionService PermissionService;

    public EmtChatAccess(EmtPermissionService permissions)
    {
        PermissionService = permissions;
    }

    public bool CanAsk(Guid userId) => PermissionService.HasPermission(userId, Permissions.REPORT_ERRORS);

    public bool IsAgent(Guid userId) => PermissionService.HasPermission(userId, Permissions.MANAGE_ERRORS);

    public IReadOnlyCollection<Guid> GetAskers() => PermissionService.GetUsersWithPermission(Permissions.REPORT_ERRORS);

    public IReadOnlyCollection<Guid> GetAgents() => PermissionService.GetUsersWithPermission(Permissions.MANAGE_ERRORS);

    public string GetDisplayName(Guid userId) => PermissionService.TryGetDisplayName(userId, out var name) ? name : userId.ToString();
}
