using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt_Server.Chat;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class QuickMessageTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Agent = Guid.NewGuid();

    private readonly ApplyingIlp Ilp = new();
    private readonly FakeAccess Access = new();
    private readonly List<long> Changes = [];
    private QuickMessageService Service = null!;

    [TestInitialize]
    public void Setup()
    {
        _ = Access.Askers.Add(Owner);
        _ = Access.Agents.Add(Agent);
        Service = Start();
        Service.Changed = Changes.Add;
    }

    private QuickMessageService Start()
    {
        var store = new IlpChatStore(Ilp, "Emt/Chat");
        Assert.IsTrue(store.TryEnsureRoots());
        var service = new QuickMessageService(store, Access);
        Assert.IsTrue(service.TryLoad());
        return service;
    }

    private static QuickMessage Item(string text) => new(Guid.NewGuid(), text);

    [TestMethod]
    public void The_list_keeps_its_order_and_survives_a_restart()
    {
        var items = new[] { Item(" b "), Item("a"), Item("c") };
        Assert.IsTrue(Service.Save(Agent, items, 0).Successful);
        Assert.IsTrue(Service.Save(Agent, items.Reverse().ToList(), 1).Successful);

        var list = Start().Get(Agent).Value!;
        CollectionAssert.AreEqual(new[] { "c", "a", "b" }, list.Items.Select(item => item.Text).ToArray());
        Assert.AreEqual(2, list.Version);
        CollectionAssert.AreEqual(new long[] { 1, 2 }, Changes);
    }

    [TestMethod]
    public void Both_sides_get_the_same_list_and_the_owner_side_cannot_save()
    {
        _ = Service.Save(Agent, [Item("a"), Item("b")], 0);

        CollectionAssert.AreEqual(new[] { "a", "b" }, Service.Get(Owner).Value!.Items.Select(item => item.Text).ToArray());
        Assert.AreEqual(Reasons.FORBIDDEN, Service.Save(Owner, [], 1).Reason);
        Assert.AreEqual(Reasons.FORBIDDEN, Service.Get(Guid.NewGuid()).Reason);
    }

    [TestMethod]
    public void Fields_of_an_older_list_are_ignored()
    {
        var stored = Newtonsoft.Json.Linq.JToken.Parse($$"""[{ "Id": "{{Guid.NewGuid()}}", "Text": "a", "ForOwner": true, "ForAgent": false, "Active": false }]""");
        Assert.IsTrue(QuickMessage.TryParseList(stored, out var items));
        Assert.AreEqual("a", items.Single().Text);
    }

    [TestMethod]
    public void A_list_changed_by_somebody_else_is_refused_with_the_current_one()
    {
        _ = Service.Save(Agent, [Item("first")], 0);
        var refused = Service.Save(Agent, [Item("second")], 0);

        Assert.AreEqual(Reasons.CONFLICT, refused.Reason);
        Assert.AreEqual("first", refused.Value!.Items.Single().Text);
    }

    [TestMethod]
    public void Nothing_changes_when_ILP_refuses()
    {
        Ilp.Response = ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        Assert.AreEqual(Reasons.UNAVAILABLE, Service.Save(Agent, [Item("x")], 0).Reason);
        Assert.AreEqual((0L, 0), (Service.Get(Agent).Value!.Version, Changes.Count));
    }

    [TestMethod]
    public void A_stored_sentence_above_the_limit_stays_until_it_is_changed()
    {
        var first = Item(new string('x', 200));
        var second = Item(new string('y', 200));
        Assert.IsTrue(new IlpChatStore(Ilp, "Emt/Chat").TrySaveQuickMessages(new QuickMessageList([first, second], 1)));
        Service = Start();

        Assert.IsFalse(Service.Save(Agent, [first with { Text = new string('z', 51) }, second], 1).Successful);
        Assert.IsTrue(Service.Save(Agent, [first with { Text = new string('z', 50) }, second], 1).Successful);
    }

    [TestMethod]
    public void The_rules_name_the_broken_sentence()
    {
        string[] Keys(params QuickMessage[] items) => Service.Save(Agent, items, 0).ValidationErrors.Select(error => $"{error.Field}:{error.MessageKey}").ToArray();
        const string DUPLICATE = ChatConstants.ValidationKeys.DUPLICATE;

        CollectionAssert.AreEqual(new[] { $"Items[1].Text:{ValidationKeys.REQUIRED}" }, Keys(Item("a"), Item(" ")));
        CollectionAssert.AreEqual(new[] { $"Items[0].Text:{ValidationKeys.TOO_LONG}" }, Keys(Item(new string('x', 51))));
        CollectionAssert.AreEqual(new[] { $"Items[1].Text:{DUPLICATE}" }, Keys(Item("Help"), Item("help ")));
        CollectionAssert.AreEqual(new[] { $"Items:{ChatConstants.ValidationKeys.TOO_MANY}" }, Keys(Enumerable.Range(0, 41).Select(i => Item($"m{i}")).ToArray()));
    }
}
