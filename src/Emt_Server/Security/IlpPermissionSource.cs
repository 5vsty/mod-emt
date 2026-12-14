using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Workstations;
using System.Collections.Immutable;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using UserManagerClient = FSDEV.MOD.UserManager.UserManager_Client.UserManager_Client;

namespace FSDEV.MOD.Emt.Emt_Server.Security;

/// <summary>
/// Reads Config/Modules/Emt/permissions.json (kept up to date through a subscription) and the groups and users of UserManager.
/// The layout of the file is the one UserManager expects: Permissions → permission → scope id → list of user and group ids.
/// </summary>
public class IlpPermissionSource : IPermissionSource
{
    private const string LOG_PREFIX = $"[{nameof(IlpPermissionSource)}]";
    private const string PERMISSIONS = "Permissions";

    /// <summary>Where UserManager keeps its users (UserManager Constants.USERS_ILP_PATH).</summary>
    internal const string USERS_PATH = "Config/Modules/UserManager/users.json";

    /// <summary>The keys of a user entry in users.json that hold its name (both the schema with Alias and the one with Credentials).</summary>
    internal static class UserKeys
    {
        public const string FIRSTNAME = "Firstname";
        public const string SURNAME = "Surname";
        public const string ALIAS = "Alias";
        public const string CREDENTIALS = "Credentials";
    }

    /// <summary>
    /// The scope every permission is read from (FEATURE-2026-002, 05 ADR-007): the workstation permissions have their own scope,
    /// every other permission (the three EMT permissions) is read from the EMT scope as before.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> PermissionScopes = new Dictionary<string, string>
    {
        [Constants.Permissions.REPORT_ERRORS] = Constants.Permissions.SCOPE_ID,
        [Constants.Permissions.MANAGE_ERRORS] = Constants.Permissions.SCOPE_ID,
        [Constants.Permissions.MANAGE_CATALOG] = Constants.Permissions.SCOPE_ID,
        [WorkstationConstants.Permissions.READ] = WorkstationConstants.Permissions.SCOPE_ID,
        [WorkstationConstants.Permissions.CREATE] = WorkstationConstants.Permissions.SCOPE_ID,
        [WorkstationConstants.Permissions.EDIT] = WorkstationConstants.Permissions.SCOPE_ID,
        [WorkstationConstants.Permissions.DELETE] = WorkstationConstants.Permissions.SCOPE_ID,
    };

    public static string GetScopeOf(string permission) => PermissionScopes.TryGetValue(permission, out var scope) ? scope : Constants.Permissions.SCOPE_ID;

    private readonly IClientController Ilp;
    private readonly object ClientLock = new();

    private UserManagerClient? UserManager;
    private ImmutableDictionary<string, IReadOnlyCollection<Guid>> GrantedIds = ImmutableDictionary<string, IReadOnlyCollection<Guid>>.Empty;
    private bool PermissionsLoaded;

    public IlpPermissionSource(IClientController ilp)
    {
        Ilp = ilp;
    }

    public bool Initialize()
    {
        var result = Ilp.RegisterSubscription(Constants.Ilp.Paths.PERMISSIONS, (List<Change> _) => Reload(), true, out _);
        if (result != ExecutionResponse.SUCCEEDED)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot subscribe to {Constants.Ilp.Paths.PERMISSIONS}: {result}");
            return false;
        }

        Reload();
        _ = TryGetUserManager(out _);
        return true;
    }

    public bool TryGetGrantedIds(string permission, out IReadOnlyCollection<Guid> ids)
    {
        ids = [];
        if (!PermissionsLoaded)
        {
            return false;
        }

        // a permission that is not in the file is granted to nobody
        ids = GrantedIds.TryGetValue(permission, out var granted) ? granted : [];
        return true;
    }

    public IReadOnlyCollection<Guid> GetGroupIdsOfUser(Guid userId) =>
        TryGetUserManager(out var client) ? client.GetGroupsForUser(userId).Select(group => group.GroupId).ToList() : [];

    public bool TryGetGroupMembers(Guid groupId, out IReadOnlyCollection<Guid> members)
    {
        members = [];
        if (!TryGetUserManager(out var client) || !client.TryGetGroup(groupId, out var group))
        {
            return false;
        }

        members = group.Members.ToList();
        return true;
    }

    /// <summary>
    /// The users and their names are read from users.json on ILP directly, not through UserManager_Client: client 6.0.0 only knows the
    /// user schema with Alias/Password/Salt at the top, while UserManager stores the logins in a Credentials list since September 2026.
    /// The client then fails to parse every migrated user and its TryGetUsers gives up on the whole list, so no name was found at all
    /// (empty user choice, "unknown" in the audit). Only the name fields are read here; a broken entry is skipped, never the list.
    /// </summary>
    public bool TryGetUsers(out IReadOnlyList<EmtUser> users)
    {
        users = [];
        if (!Ilp.TryGetState(USERS_PATH, out var state) || state is not DictionaryState<StringState, IBaseState> all)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} {USERS_PATH} not found or not a dictState");
            return false;
        }

        var result = new List<EmtUser>();
        foreach (var (key, userState) in all)
        {
            if (Guid.TryParse(key.Value, out var userId) && userId != Guid.Empty && TryReadUser(userId, userState, out var user))
            {
                result.Add(user);
            }
        }

        users = result;
        return true;
    }

    /// <summary>
    /// Every login of users.json (FEATURE-2026-006): the Alias at the top (older schema) and the Alias of every credential. Read directly
    /// for the same reason as <see cref="TryGetUsers"/>; an entry that cannot be read is skipped.
    /// </summary>
    public bool TryGetLogins(out IReadOnlyCollection<string> logins)
    {
        logins = [];
        if (!Ilp.TryGetState(USERS_PATH, out var state) || state is not DictionaryState<StringState, IBaseState> all)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} {USERS_PATH} not found or not a dictState");
            return false;
        }

        var result = new List<string>();
        foreach (var (_, userState) in all)
        {
            result.AddRange(ReadLogins(userState));
        }

        logins = result;
        return true;
    }

    /// <summary>The logins of one user entry of either schema; none for an entry that is not a dictionary.</summary>
    internal static IEnumerable<string> ReadLogins(IBaseState state)
    {
        if (state is not DictionaryState<StringState, IBaseState> dict)
        {
            yield break;
        }

        var alias = ReadString(dict, UserKeys.ALIAS);
        if (alias.Length > 0)
        {
            yield return alias;
        }

        if (dict.TryGetValue(new StringState(UserKeys.CREDENTIALS), out var credentialsState) && credentialsState is ListState<IBaseState> credentials)
        {
            foreach (var credential in credentials.OfType<DictionaryState<StringState, IBaseState>>())
            {
                var login = ReadString(credential, UserKeys.ALIAS);
                if (login.Length > 0)
                {
                    yield return login;
                }
            }
        }
    }

    /// <summary>One user from users.json (see <see cref="TryGetUsers"/>).</summary>
    public bool TryGetUser(Guid userId, out EmtUser user)
    {
        user = default;
        return userId != Guid.Empty && Ilp.TryGetState($"{USERS_PATH}/{userId}", out var state) && TryReadUser(userId, state, out user);
    }

    /// <summary>The name of a user entry of either schema: first name + surname, else the login (Alias at the top or the first credential).</summary>
    internal static bool TryReadUser(Guid userId, IBaseState state, out EmtUser user)
    {
        user = default;
        if (state is not DictionaryState<StringState, IBaseState> dict)
        {
            return false;
        }

        var firstName = ReadString(dict, UserKeys.FIRSTNAME);
        var surname = ReadString(dict, UserKeys.SURNAME);
        var alias = ReadString(dict, UserKeys.ALIAS);
        if (alias.Length == 0
            && dict.TryGetValue(new StringState(UserKeys.CREDENTIALS), out var credentialsState)
            && credentialsState is ListState<IBaseState> credentials)
        {
            alias = credentials.OfType<DictionaryState<StringState, IBaseState>>().Select(credential => ReadString(credential, UserKeys.ALIAS)).FirstOrDefault(value => value.Length > 0) ?? string.Empty;
        }

        var name = GetDisplayName(firstName, surname, alias);
        if (name.Length == 0)
        {
            return false;
        }

        user = new EmtUser(userId, name);
        return true;
    }

    private static string ReadString(DictionaryState<StringState, IBaseState> dict, string key) =>
        dict.TryGetValue(new StringState(key), out var value) && value is StringState text ? text.Value?.Trim() ?? string.Empty : string.Empty;

    public static string GetDisplayName(string firstName, string surname, string alias)
    {
        var name = $"{firstName} {surname}".Trim();
        return name.Length > 0 ? name : alias;
    }

    private bool TryGetUserManager(out UserManagerClient client)
    {
        lock (ClientLock)
        {
            if (UserManager is null && !UserManagerClient.TryCreateUserManagerClient(Ilp, out UserManager))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} UserManager is not available, all permission checks are denied until it is");
            }

            client = UserManager!;
            return UserManager is not null;
        }
    }

    private void Reload()
    {
        if (!Ilp.TryGetState(Constants.Ilp.Paths.PERMISSIONS, out var state) || state is not DictionaryState<StringState, IBaseState> file)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {Constants.Ilp.Paths.PERMISSIONS} not found or not a dictState");
            GrantedIds = ImmutableDictionary<string, IReadOnlyCollection<Guid>>.Empty;
            PermissionsLoaded = false;
            return;
        }

        var result = ImmutableDictionary.CreateBuilder<string, IReadOnlyCollection<Guid>>();
        if (file.TryGetValue(new StringState(PERMISSIONS), out var permissionsState) && permissionsState is DictionaryState<StringState, IBaseState> permissions)
        {
            foreach (var (permissionName, permissionState) in permissions)
            {
                if (permissionState is not DictionaryState<StringState, IBaseState> byScope
                    || !byScope.TryGetValue(new StringState(GetScopeOf(permissionName.Value)), out var membersState)
                    || membersState is not ListState<IBaseState> members)
                {
                    continue;
                }

                result[permissionName.Value] = members.OfType<StringState>().Select(member => Guid.TryParse(member.Value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
            }
        }

        GrantedIds = result.ToImmutable();
        PermissionsLoaded = true;
    }
}
