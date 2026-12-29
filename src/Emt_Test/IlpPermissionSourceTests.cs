using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt_Server.Security;
using System.Reflection;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>
/// permissions.json of the other modules has an "Index" next to the scope id of every permission (display order in UserManager).
/// The EMT file has it too, so reading the file must not be disturbed by it.
/// </summary>
[TestClass]
public class IlpPermissionSourceTests
{
    private static readonly Guid Admin = Guid.Parse("bd8f31f8-a52c-4781-a2b3-32e7f2e56060");

    private static DictionaryState<StringState, IBaseState> PermissionFile()
    {
        var file = new DictionaryState<StringState, IBaseState>(Constants.Ilp.Paths.PERMISSIONS);
        file[new StringState("ModuleId")] = new StringState(Constants.Permissions.MODULE_ID);
        file[new StringState("Name")] = new StringState("EMT");

        var permissions = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
        var index = 1;
        foreach (var name in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            var permission = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
            permission[new StringState("Index")] = new IntState(index++);
            var members = new ListState<IBaseState>(Guid.NewGuid().ToString());
            members.Add(new StringState(Admin.ToString()));
            permission[new StringState(Constants.Permissions.SCOPE_ID)] = members;
            permissions[new StringState(name)] = permission;
        }

        file[new StringState("Permissions")] = permissions;
        return file;
    }

    [TestMethod]
    public void Permission_file_with_Index_is_read_and_grants_the_admin_user()
    {
        var ilp = new FakeIlp();
        ilp.Put(PermissionFile());
        var source = new IlpPermissionSource(ilp);

        typeof(IlpPermissionSource).GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(source, null);

        foreach (var permission in new[] { Constants.Permissions.REPORT_ERRORS, Constants.Permissions.MANAGE_ERRORS, Constants.Permissions.MANAGE_CATALOG })
        {
            Assert.IsTrue(source.TryGetGrantedIds(permission, out var ids), permission);
            CollectionAssert.AreEqual(new[] { Admin }, ids.ToArray(), permission);
        }
    }

    private static DictionaryState<StringState, IBaseState> UserState(Guid id, params (string Key, IBaseState Value)[] fields)
    {
        var user = new DictionaryState<StringState, IBaseState>($"{IlpPermissionSource.USERS_PATH}/{id}");
        foreach (var (key, value) in fields)
        {
            user[new StringState(key)] = value;
        }

        return user;
    }

    /// <summary>
    /// users.json as UserManager writes it since the Credentials schema, mixed with an entry of the older schema (Alias at the top) and a
    /// broken one. UserManager_Client 6.0.0 rejects the whole list then; EMT reads the names itself and only skips the broken entry.
    /// </summary>
    [TestMethod]
    public void Users_of_both_schemas_are_read_and_a_broken_entry_does_not_hide_the_others()
    {
        var named = Guid.NewGuid();
        var legacy = Guid.NewGuid();
        var loginOnly = Guid.NewGuid();
        var broken = Guid.NewGuid();

        var credentials = new ListState<IBaseState>($"{IlpPermissionSource.USERS_PATH}/{loginOnly}/Credentials");
        var credential = new DictionaryState<StringState, IBaseState>(Guid.NewGuid().ToString());
        credential[new StringState("Alias")] = new StringState("scanner01");
        credential[new StringState("Password")] = new StringState("x");
        credential[new StringState("Salt")] = new StringState("y");
        credentials.Add(credential);

        var users = new DictionaryState<StringState, IBaseState>(IlpPermissionSource.USERS_PATH);
        var states = new[]
        {
            UserState(named, ("Firstname", new StringState("Anna")), ("Surname", new StringState("Admin")), ("Credentials", new ListState<IBaseState>(Guid.NewGuid().ToString()))),
            UserState(legacy, ("Firstname", new StringState("")), ("Surname", new StringState("")), ("Alias", new StringState("ben"))),
            UserState(loginOnly, ("Firstname", new StringState("")), ("Surname", new StringState("")), ("Credentials", credentials)),
            UserState(broken, ("Firstname", new IntState(1))),
        };

        var ilp = new FakeIlp();
        foreach (var (id, state) in new[] { named, legacy, loginOnly, broken }.Zip(states))
        {
            users[new StringState(id.ToString())] = state;
            ilp.Put(state);
        }

        users[new StringState("not-a-guid")] = new StringState("x");
        ilp.Put(users);
        var source = new IlpPermissionSource(ilp);

        Assert.IsTrue(source.TryGetUsers(out var all));
        CollectionAssert.AreEquivalent(new[] { (named, "Anna Admin"), (legacy, "ben"), (loginOnly, "scanner01") }, all.Select(user => (user.UserId, user.DisplayName)).ToArray());

        Assert.IsTrue(source.TryGetUser(loginOnly, out var single));
        Assert.AreEqual("scanner01", single.DisplayName);
        Assert.IsFalse(source.TryGetUser(broken, out _), "no name");
        Assert.IsFalse(source.TryGetUser(Guid.NewGuid(), out _), "unknown");

        var permissions = new EmtPermissionService(source);
        Assert.IsTrue(permissions.TryGetDisplayName(named, out var name));
        Assert.AreEqual("Anna Admin", name);
        CollectionAssert.AreEqual(new[] { "Anna Admin", "ben", "scanner01" }, permissions.GetAllUsers().Select(user => user.DisplayName).ToArray(), "sorted by name");
    }
}
