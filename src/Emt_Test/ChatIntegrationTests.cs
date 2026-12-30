using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Chat;
using FSDEV.MOD.Emt.Emt_Server.Chat.Integration;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Env = FSDEV.MOD.Emt.Emt_Test.TestEnvironment;
using Requests = FSDEV.MOD.Emt.Emt.Chat.ChatConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

/// <summary>The chat on the real errors and permissions of EMT, through the message handler. anna and chris report, ben and gil manage, hana does both, dora has nothing.</summary>
[TestClass]
public class ChatIntegrationTests
{
    private readonly Env Emt = new();
    private readonly ApplyingIlp Ilp = new();
    private readonly InlineQueue Queue = new();
    private readonly FakePushSender Sender = new();
    private readonly FakeChatPublisher Publisher = new();
    private ChatModule Module = null!;
    private ChatNotificationObserver Notifications = null!;

    [TestInitialize]
    public void Setup()
    {
        var access = new EmtChatAccess(Emt.Permissions);
        Module = ChatModule.Build(new IlpChatStore(Ilp, "Emt/Chat"), access, Sender, Emt.Index, Emt.Errors, Emt.Clock, Queue);
        Notifications = new ChatNotificationObserver(Module.Chat!, access, Publisher, Queue);
        Module.Chat!.AddObserver(Notifications);
    }

    private static JObject Ask(ChatMessageHandler handler, Guid user, string function, params (string Key, JToken Value)[] fields)
    {
        var message = new JObject { ["ID"] = Constants.Frontend.EMT_GUID, [function] = "token" };
        foreach (var (key, value) in fields)
        {
            message[key] = value;
        }

        var context = Env.CreateContext(user, message);
        handler.HandleMessage(context);
        var response = (JObject)context.ResponseQueue.Single()[0];
        Assert.AreEqual("token", response[function.Replace("func", "funcResponse")]!.Value<string>());
        return response;
    }

    private JObject Ask(Guid user, string function, params (string Key, JToken Value)[] fields) => Ask(Module.Handler, user, function, fields);

    private JObject Send(Guid user, Guid error, string text = "hello") => Ask(user, Requests.SEND_MESSAGE, ("TopicId", error.ToString()), ("ClientMessageId", Guid.NewGuid().ToString()), ("Text", text));

    private static void AssertRefused(string reason, JObject response)
    {
        Assert.IsFalse(response["Successful"]!.Value<bool>());
        Assert.AreEqual(reason, response["Reason"]!.Value<string>(), response.ToString());
    }

    private List<(IReadOnlyCollection<Guid> Users, JObject Message)> Pushes(string function) =>
        Sender.Sent.Select(sent => (sent.Users, (JObject)sent.Message.Single())).Where(sent => sent.Item2.ContainsKey(function)).ToList();

    [TestMethod]
    public void A_message_reaches_the_reporter_and_every_manager()
    {
        var error = Emt.Submit();
        var response = Send(Env.Anna, error.Id, "<b>x</b>");
        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());

        var (users, push) = Pushes(ChatConstants.Push.MESSAGE_ADDED).Single();
        CollectionAssert.AreEquivalent(new[] { Env.Anna, Env.Ben, Env.Gil, Env.Hana }, users.ToArray());
        Assert.AreEqual("<b>x</b>", push["Message"]!["Text"]!.Value<string>());
        Assert.AreEqual("anna", push["Message"]!["UserName"]!.Value<string>());
        Assert.AreEqual(error.ErrorNumber, push["Topic"]!["Reference"]!.Value<string>());
        Assert.AreEqual(error.CodeTitle, push["Topic"]!["Title"]!.Value<string>());
        Assert.IsFalse(push.ToString().Contains(error.ErrorCode, StringComparison.Ordinal), "the reporter never sees the error code");
        Assert.IsNull(push["ErrorId"], "the shell can replace the ID of a message with an ErrorId");
    }

    [TestMethod]
    public void The_list_starts_with_every_open_error_of_the_reporter()
    {
        var error = Emt.Submit();
        var list = Ask(Env.Anna, Requests.GET_CONVERSATIONS);
        var entry = (JObject)list["Conversations"]!.Single();
        Assert.AreEqual(error.Id.ToString(), entry["Topic"]!["TopicId"]!.Value<string>());
        Assert.AreEqual("Owner", entry["Side"]!.Value<string>());
        Assert.AreEqual(JTokenType.Null, entry["LastMessage"]!.Type);
        Assert.AreEqual(error.ReportedAt, entry["Topic"]!["CreatedAt"]!.Value<long>(), "the list shows it as long as nobody has written");
        Assert.AreEqual(Env.Anna.ToString(), list["UserId"]!.Value<string>(), "the list marks the own messages with it");
        Assert.AreEqual(0, Ask(Env.Ben, Requests.GET_CONVERSATIONS)["Conversations"]!.Count());

        _ = Send(Env.Ben, error.Id);
        list = Ask(Env.Anna, Requests.GET_CONVERSATIONS);
        Assert.AreEqual((1, 1), (list["TotalUnread"]!.Value<int>(), list["Conversations"]![0]!["Unread"]!.Value<int>()));
        Assert.AreEqual(0, Ask(Env.Anna, Requests.MARK_READ, ("TopicId", error.Id.ToString()), ("Seq", 1))["TotalUnread"]!.Value<int>());
        CollectionAssert.AreEqual(new[] { Env.Anna }, Pushes(ChatConstants.Push.CONVERSATION_CHANGED).Single().Users.ToArray());
    }

    [TestMethod]
    public void The_error_of_somebody_else_is_refused_for_reading_sending_and_marking()
    {
        var error = Emt.Submit(Env.Anna);
        _ = Send(Env.Anna, error.Id);
        foreach (var user in new[] { Env.Chris, Env.Dora })
        {
            AssertRefused(Reasons.FORBIDDEN, Ask(user, Requests.GET_MESSAGES, ("TopicId", error.Id.ToString())));
            AssertRefused(Reasons.FORBIDDEN, Send(user, error.Id));
            AssertRefused(Reasons.FORBIDDEN, Ask(user, Requests.MARK_READ, ("TopicId", error.Id.ToString()), ("Seq", 1)));
        }

        AssertRefused(Reasons.FORBIDDEN, Ask(Env.Anna, Requests.SAVE_QUICK_MESSAGES, ("Items", new JArray()), ("ExpectedVersion", 0)));
    }

    [TestMethod]
    public void Broken_payloads_are_refused()
    {
        var id = Emt.Submit().Id.ToString();
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.GET_MESSAGES, ("TopicId", "x")));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.GET_MESSAGES, ("TopicId", id), ("BeforeSeq", "x")));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.GET_CONVERSATIONS, ("Skip", -1)));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.SEND_MESSAGE, ("TopicId", id), ("Text", "x")));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.SEND_MESSAGE, ("TopicId", id), ("ClientMessageId", Guid.NewGuid().ToString()), ("Text", 5)));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Anna, Requests.MARK_READ, ("TopicId", id), ("Seq", 99999999999999999)));
        AssertRefused(Reasons.VALIDATION_FAILED, Ask(Env.Ben, Requests.SAVE_QUICK_MESSAGES, ("Items", new JArray(new JObject())), ("ExpectedVersion", 0)));
    }

    [TestMethod]
    public void A_lost_permission_ends_the_pushes()
    {
        var error = Emt.Submit();
        Emt.Source.Revoke(Constants.Permissions.REPORT_ERRORS, Env.Anna);
        Emt.Source.Revoke(Constants.Permissions.MANAGE_ERRORS, Env.Gil);
        _ = Send(Env.Ben, error.Id);

        CollectionAssert.AreEquivalent(new[] { Env.Ben, Env.Hana }, Pushes(ChatConstants.Push.MESSAGE_ADDED).Single().Users.ToArray());
        AssertRefused(Reasons.FORBIDDEN, Send(Env.Anna, error.Id));
    }

    [TestMethod]
    public void An_error_with_a_ticket_can_still_be_talked_about()
    {
        var error = Emt.Submit();
        var linked = error.Clone();
        linked.TicketGuid = Guid.NewGuid();
        Emt.Index.Set(linked);
        Assert.IsTrue(Send(Env.Anna, error.Id)["Successful"]!.Value<bool>());
    }

    [TestMethod]
    public void The_conversation_goes_when_the_error_ends_and_the_error_stays()
    {
        var cancelled = Emt.Submit(codeId: Emt.ScanCode);
        var resolved = Emt.Submit(codeId: Emt.GenCode);
        _ = Send(Env.Anna, cancelled.Id);
        _ = Send(Env.Anna, resolved.Id);
        Queue.RunDelayed();
        Assert.AreEqual(6, Publisher.Active.Count);

        Assert.IsTrue(Emt.Errors.Cancel(Env.Anna, cancelled.Id, cancelled.Version, null).Successful);
        Assert.AreEqual(1, Module.Chat!.Count);
        Assert.IsTrue(Emt.Errors.Resolve(Env.Ben, resolved.Id, resolved.Version, null).Successful);
        Assert.AreEqual(0, Module.Chat.Count);

        Assert.AreEqual(0, Publisher.Active.Count, "their notifications are archived");
        Assert.IsTrue(Emt.Index.TryGet(resolved.Id, out _));
        Assert.IsFalse(Ilp.TryGetState($"Emt/Chat/Conversations/{resolved.Id}", out _));
        AssertRefused(ChatConstants.Reasons.TOPIC_CLOSED, Ask(Env.Anna, Requests.GET_MESSAGES, ("TopicId", resolved.Id.ToString())));
        var deleted = Pushes(ChatConstants.Push.CONVERSATION_CHANGED).Last();
        Assert.AreEqual(ChatConstants.ChangeTypes.DELETED, deleted.Message["ChangeType"]!.Value<string>());
        CollectionAssert.Contains(deleted.Users.ToArray(), Env.Anna);
    }

    [TestMethod]
    public void Acknowledge_all_deletes_the_conversations_of_the_errors_it_closes()
    {
        foreach (var code in new[] { Emt.ScanCode, Emt.GenCode })
        {
            _ = Send(Env.Anna, Emt.Submit(codeId: code).Id);
        }

        var other = Emt.Submit(Env.Chris);
        _ = Send(Env.Chris, other.Id);

        Assert.AreEqual(2, Emt.Errors.AcknowledgeAll(Env.Anna, null).Value!.Closed);
        Assert.AreEqual(1, Module.Chat!.Count);
        Assert.IsTrue(Module.Chat.TryGetConversation(other.Id, out _));
    }

    [TestMethod]
    public void Every_ended_status_and_a_missing_error_are_cleaned_up_later()
    {
        foreach (var status in new[] { ErrorStatus.Resolved, ErrorStatus.Closed, ErrorStatus.Rejected, ErrorStatus.Cancelled })
        {
            var error = Emt.Submit();
            _ = Send(Env.Anna, error.Id);
            _ = Emt.SetLegacyStatus(error, status, Emt.Clock.UtcNowMs);
        }

        var gone = Emt.Submit();
        _ = Send(Env.Anna, gone.Id);
        _ = Emt.Index.Remove(gone.Id);
        var open = Emt.Submit();
        _ = Send(Env.Anna, open.Id);

        Ilp.Response = ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        Assert.AreEqual(0, Module.Retention!.RunOnce());
        Ilp.Response = ExecutionResponse.SUCCEEDED;
        Assert.AreEqual(5, Module.Retention.RunOnce());
        Assert.AreEqual(0, Module.Retention.RunOnce());
        Assert.IsTrue(Module.Chat!.TryGetConversation(open.Id, out _));
    }

    [TestMethod]
    public void Many_messages_are_one_notification_for_each_manager_until_it_is_read()
    {
        var error = Emt.Submit();
        for (var i = 0; i < 10; i++)
        {
            _ = Send(Env.Anna, error.Id);
        }

        Queue.RunDelayed();
        CollectionAssert.AreEquivalent(new[] { Env.Ben, Env.Gil, Env.Hana }, Publisher.Active.Values);
        Assert.AreEqual(3, Publisher.Published);

        _ = Ask(Env.Ben, Requests.MARK_READ, ("TopicId", error.Id.ToString()), ("Seq", 3));
        Assert.IsTrue(Publisher.Active.ContainsValue(Env.Ben), "read in part");
        _ = Ask(Env.Ben, Requests.MARK_READ, ("TopicId", error.Id.ToString()), ("Seq", 10));
        CollectionAssert.AreEquivalent(new[] { Env.Gil, Env.Hana }, Publisher.Active.Values);

        _ = Send(Env.Gil, error.Id);
        Assert.AreEqual(0, Publisher.Active.Count, "one answer is enough for everybody");
        _ = Send(Env.Anna, error.Id);
        Queue.RunDelayed();
        Assert.AreEqual(6, Publisher.Published);
    }

    [TestMethod]
    public void Nobody_is_notified_who_read_in_time_or_reported_the_error()
    {
        var error = Emt.Submit(Env.Hana);
        _ = Send(Env.Hana, error.Id);
        _ = Ask(Env.Ben, Requests.MARK_READ, ("TopicId", error.Id.ToString()), ("Seq", 1));
        Queue.RunDelayed();
        CollectionAssert.AreEqual(new[] { Env.Gil }, Publisher.Active.Values);
    }

    [TestMethod]
    public void A_missing_Notifications_module_never_stops_a_message_and_left_overs_are_archived_later()
    {
        var error = Emt.Submit();
        Publisher.Fail = true;
        Assert.IsTrue(Send(Env.Anna, error.Id)["Successful"]!.Value<bool>());
        Queue.RunDelayed();

        Publisher.Fail = false;
        _ = Send(Env.Anna, error.Id);
        Queue.RunDelayed();
        Assert.AreEqual(3, Publisher.Active.Count);

        Publisher.Fail = true;
        Assert.IsTrue(Emt.Errors.Cancel(Env.Anna, error.Id, error.Version, null).Successful);
        Assert.AreEqual((0, 3), (Module.Chat!.Count, Publisher.Active.Count));
        Publisher.Fail = false;
        Notifications.RetryLeftOver();
        Assert.AreEqual(0, Publisher.Active.Count);
    }

    [TestMethod]
    public void A_chat_that_cannot_start_answers_Unavailable_and_the_errors_go_on()
    {
        var env = new Env();
        var module = ChatModule.Build(new IlpChatStore(new FakeIlp { Failure = new InvalidOperationException("down") }, "Emt/Chat"), new EmtChatAccess(env.Permissions), Sender, env.Index, env.Errors, env.Clock, Queue);

        Assert.IsNull(module.Chat);
        AssertRefused(Reasons.UNAVAILABLE, Ask(module.Handler, Env.Anna, Requests.GET_CONVERSATIONS));
        _ = env.Submit();
    }

    [TestMethod]
    public void The_chat_is_only_on_when_the_config_says_so()
    {
        Assert.IsFalse(ChatConfig.IsEnabled(null));
        Assert.IsFalse(ChatConfig.IsEnabled(new JObject()));
        Assert.IsFalse(ChatConfig.IsEnabled(JObject.Parse("{\"Chat\":true}")));
        Assert.IsFalse(ChatConfig.IsEnabled(JObject.Parse("{\"Chat\":{\"Enabled\":\"true\"}}")));
        Assert.IsTrue(ChatConfig.IsEnabled(JObject.Parse("{\"Chat\":{\"Enabled\":true}}")));
    }

    [TestMethod]
    public void Quick_messages_go_through_the_handler_and_are_announced_to_everybody_of_the_chat()
    {
        var item = new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Text"] = "On my way" };
        var saved = Ask(Env.Ben, Requests.SAVE_QUICK_MESSAGES, ("Items", new JArray(item)), ("ExpectedVersion", 0));
        Assert.AreEqual(1, saved["Version"]!.Value<int>());
        CollectionAssert.AreEquivalent(new[] { Env.Anna, Env.Chris, Env.Ben, Env.Gil, Env.Hana }, Pushes(ChatConstants.Push.QUICK_MESSAGES_CHANGED).Single().Users.ToArray());

        var conflict = Ask(Env.Gil, Requests.SAVE_QUICK_MESSAGES, ("Items", new JArray()), ("ExpectedVersion", 0));
        AssertRefused(Reasons.CONFLICT, conflict);
        Assert.AreEqual(1, conflict["Items"]!.Count());
        Assert.AreEqual(1, Ask(Env.Anna, Requests.GET_QUICK_MESSAGES)["Items"]!.Count(), "the reporter gets the same list");
    }
}
