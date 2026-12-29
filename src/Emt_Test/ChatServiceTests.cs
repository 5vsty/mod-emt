using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Chat;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class ChatServiceTests
{
    private static readonly Guid Owner = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherOwner = Guid.Parse("c0000000-0000-0000-0000-000000000002");
    private static readonly Guid AgentA = Guid.Parse("c0000000-0000-0000-0000-000000000003");
    private static readonly Guid AgentB = Guid.Parse("c0000000-0000-0000-0000-000000000004");
    private static readonly Guid Stranger = Guid.Parse("c0000000-0000-0000-0000-000000000005");

    private readonly ApplyingIlp Ilp = new();
    private readonly FakeTopics Topics = new();
    private readonly FakeAccess Access = new();
    private readonly FakeClock Clock = new();
    private readonly RecordingChatObserver Observer = new();
    private ChatService Chat = null!;

    [TestInitialize]
    public void Setup()
    {
        Access.Askers.UnionWith([Owner, OtherOwner]);
        Access.Agents.UnionWith([AgentA, AgentB]);
        Chat = Start();
        Chat.AddObserver(Observer);
    }

    /// <summary>Like a restart of the module on the same ILP.</summary>
    private ChatService Start()
    {
        var store = new IlpChatStore(Ilp, "Emt/Chat");
        Assert.IsTrue(store.TryEnsureRoots());
        var chat = new ChatService(store, Topics, Access, Clock);
        Assert.IsTrue(chat.TryLoad());
        return chat;
    }

    private ChatMessage Send(Guid user, Guid topic, string text = "hello")
    {
        Clock.UtcNowMs++;
        var result = Chat.Send(user, topic, Guid.NewGuid(), text);
        Assert.IsTrue(result.Successful, result.Reason);
        return result.Value!.Message;
    }

    private static int Total(ChatService chat, Guid user) => chat.GetConversations(user, 0).Value!.TotalUnread;

    [TestMethod]
    public void Only_the_owner_and_the_agents_enter_a_conversation()
    {
        var topic = Topics.Add(Owner);
        _ = Send(Owner, topic.Id);

        foreach (var user in new[] { OtherOwner, Stranger })
        {
            Assert.AreEqual(Reasons.FORBIDDEN, Chat.GetMessages(user, topic.Id, null).Reason);
            Assert.AreEqual(Reasons.FORBIDDEN, Chat.Send(user, topic.Id, Guid.NewGuid(), "x").Reason);
            Assert.AreEqual(Reasons.FORBIDDEN, Chat.MarkRead(user, topic.Id, 1).Reason);
        }

        Assert.AreEqual(Reasons.FORBIDDEN, Chat.GetConversations(Stranger, 0).Reason);
        Assert.AreEqual(0, Chat.GetConversations(OtherOwner, 0).Value!.Entries.Count);
        Assert.AreEqual(Reasons.NOT_FOUND, Chat.GetMessages(AgentA, Guid.NewGuid(), null).Reason);
        Assert.AreEqual(1, Chat.GetMessages(AgentA, topic.Id, null).Value!.Messages.Count);
    }

    [TestMethod]
    public void An_owner_who_is_an_agent_too_is_on_the_owner_side_of_the_own_topic()
    {
        _ = Access.Agents.Add(Owner);
        var own = Topics.Add(Owner);
        var other = Topics.Add(OtherOwner);

        Assert.AreEqual(ChatSide.Owner, Send(Owner, own.Id).Side);
        Assert.AreEqual(ChatSide.Agent, Send(Owner, other.Id).Side);
        Assert.AreEqual(2, Chat.GetConversations(Owner, 0).Value!.Entries.Count, "each topic once");
    }

    [TestMethod]
    public void A_closed_topic_is_neither_read_nor_written_nor_listed()
    {
        var topic = Topics.Add(Owner);
        _ = Send(Owner, topic.Id);
        Topics.Close(topic.Id);

        foreach (var user in new[] { Owner, AgentA })
        {
            Assert.AreEqual(ChatConstants.Reasons.TOPIC_CLOSED, Chat.GetMessages(user, topic.Id, null).Reason);
            Assert.AreEqual(ChatConstants.Reasons.TOPIC_CLOSED, Chat.Send(user, topic.Id, Guid.NewGuid(), "x").Reason);
            Assert.AreEqual(0, Chat.GetConversations(user, 0).Value!.Entries.Count);
            Assert.AreEqual(0, Total(Chat, user));
        }
    }

    [TestMethod]
    public void The_newest_is_first_and_only_the_owner_sees_topics_without_a_message()
    {
        var silent = Topics.Add(Owner);
        var older = Topics.Add(Owner);
        var newer = Topics.Add(Owner);
        _ = Send(Owner, older.Id);
        _ = Send(AgentA, newer.Id);
        var justReported = Topics.Add(Owner, createdAt: Clock.UtcNowMs + 1);

        CollectionAssert.AreEqual(new[] { justReported.Id, newer.Id, older.Id, silent.Id }, Chat.GetConversations(Owner, 0).Value!.Entries.Select(entry => entry.Topic.Id).ToArray());
        CollectionAssert.AreEqual(new[] { newer.Id, older.Id }, Chat.GetConversations(AgentB, 0).Value!.Entries.Select(entry => entry.Topic.Id).ToArray());
    }

    [TestMethod]
    public void The_list_is_read_in_pages_but_the_unread_messages_are_all_counted()
    {
        for (var i = 0; i < 51; i++)
        {
            _ = Send(Owner, Topics.Add(Owner).Id);
        }

        var first = Chat.GetConversations(AgentA, 0).Value!;
        var second = Chat.GetConversations(AgentA, 50).Value!;
        Assert.AreEqual((50, true, 51), (first.Entries.Count, first.HasMore, first.TotalUnread));
        Assert.AreEqual((1, false), (second.Entries.Count, second.HasMore));
    }

    [TestMethod]
    public void The_same_client_message_id_is_one_message()
    {
        var topic = Topics.Add(Owner);
        var id = Guid.NewGuid();
        var first = Chat.Send(Owner, topic.Id, id, "once").Value!;
        var second = Chat.Send(Owner, topic.Id, id, "once").Value!;

        Assert.IsFalse(first.Duplicate);
        Assert.IsTrue(second.Duplicate);
        Assert.AreEqual(first.Message, second.Message);
        Assert.AreEqual(1, Observer.Added.Count);
        Assert.AreEqual(2, Chat.Send(AgentA, topic.Id, id, "id of somebody else").Value!.Message.Seq);
    }

    [TestMethod]
    public void The_text_is_trimmed_and_checked()
    {
        var topic = Topics.Add(Owner);
        Assert.AreEqual("a\n b", Send(Owner, topic.Id, "  a\r\n b \n").Text);
        Assert.AreEqual(Reasons.VALIDATION_FAILED, Chat.Send(Owner, topic.Id, Guid.NewGuid(), " \n ").Reason);
        Assert.AreEqual(Reasons.VALIDATION_FAILED, Chat.Send(Owner, topic.Id, Guid.NewGuid(), new string('x', 1001)).Reason);
        Assert.IsTrue(Chat.Send(Owner, topic.Id, Guid.NewGuid(), new string('x', 1000)).Successful);
    }

    [TestMethod]
    public void A_conversation_takes_500_messages_in_blocks_of_50_and_is_the_same_after_a_restart()
    {
        var topic = Topics.Add(Owner);
        for (var i = 1; i <= 500; i++)
        {
            Assert.AreEqual(i, Send(i % 2 == 0 ? AgentA : Owner, topic.Id, $"m{i}").Seq);
            if (i is 50 or 51)
            {
                Assert.AreEqual(i == 51, Ilp.TryGetState($"Emt/Chat/Conversations/{topic.Id}/Messages/1", out _));
            }
        }

        Assert.AreEqual(ChatConstants.Reasons.LIMIT_REACHED, Chat.Send(Owner, topic.Id, Guid.NewGuid(), "501").Reason);
        Assert.IsFalse(Chat.GetMessages(Owner, topic.Id, null).Value!.CanSend);
        Assert.IsTrue(Ilp.TryGetState($"Emt/Chat/Conversations/{topic.Id}/Messages/9", out _));
        Assert.IsFalse(Ilp.TryGetState($"Emt/Chat/Conversations/{topic.Id}/Messages/10", out _));

        var restarted = Start();
        Assert.IsTrue(Chat.TryGetConversation(topic.Id, out var before));
        Assert.IsTrue(restarted.TryGetConversation(topic.Id, out var after));
        CollectionAssert.AreEqual(before.Messages, after.Messages);
        CollectionAssert.AreEquivalent(before.ReadState, after.ReadState);

        var newest = restarted.GetMessages(Owner, topic.Id, null).Value!;
        var oldest = restarted.GetMessages(Owner, topic.Id, 21).Value!;
        Assert.AreEqual((451, 500, true), (newest.Messages[0].Seq, newest.Messages[^1].Seq, newest.HasMore));
        Assert.AreEqual((1, 20, false), (oldest.Messages[0].Seq, oldest.Messages[^1].Seq, oldest.HasMore));
    }

    [TestMethod]
    public void Nothing_is_taken_over_and_nobody_is_told_when_ILP_refuses()
    {
        var topic = Topics.Add(Owner);
        Ilp.Response = ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        Assert.AreEqual(Reasons.UNAVAILABLE, Chat.Send(Owner, topic.Id, Guid.NewGuid(), "x").Reason);
        Assert.IsFalse(Chat.TryGetConversation(topic.Id, out _));

        Ilp.Response = ExecutionResponse.SUCCEEDED;
        _ = Send(Owner, topic.Id);
        Ilp.Response = ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        Assert.AreEqual(Reasons.UNAVAILABLE, Chat.Send(Owner, topic.Id, Guid.NewGuid(), "x").Reason);
        Assert.AreEqual(Reasons.UNAVAILABLE, Chat.MarkRead(AgentA, topic.Id, 1).Reason);
        Assert.IsFalse(Chat.DeleteConversation(topic.Id));
        Assert.AreEqual(1, Total(Chat, AgentA));
        Assert.AreEqual((1, 0, 0), (Observer.Added.Count, Observer.Read.Count, Observer.Deleted.Count));
    }

    [TestMethod]
    public void Messages_sent_at_the_same_time_get_numbers_without_gaps()
    {
        var topic = Topics.Add(Owner);
        _ = Parallel.For(0, 60, i => Assert.IsTrue(Chat.Send(i % 2 == 0 ? Owner : AgentA, topic.Id, Guid.NewGuid(), $"m{i}").Successful));

        Assert.IsTrue(Start().TryGetConversation(topic.Id, out var conversation));
        CollectionAssert.AreEqual(Enumerable.Range(1, 60).ToArray(), conversation.Messages.Select(message => message.Seq).ToArray());
    }

    [TestMethod]
    public void An_answer_of_one_agent_clears_the_conversation_for_all_agents()
    {
        var topic = Topics.Add(Owner);
        _ = Send(Owner, topic.Id);
        _ = Send(Owner, topic.Id);
        Assert.AreEqual((2, 2, 0), (Total(Chat, AgentA), Total(Chat, AgentB), Total(Chat, Owner)));

        _ = Send(AgentA, topic.Id);
        Assert.AreEqual((0, 0, 1), (Total(Chat, AgentA), Total(Chat, AgentB), Total(Chat, Owner)));

        _ = Send(Owner, topic.Id);
        Assert.AreEqual((1, 1, 0), (Total(Chat, AgentA), Total(Chat, AgentB), Total(Chat, Owner)));
    }

    [TestMethod]
    public void Reading_never_goes_back_and_never_beyond_the_last_message()
    {
        var topic = Topics.Add(Owner);
        _ = Send(Owner, topic.Id);
        _ = Send(Owner, topic.Id);

        Assert.AreEqual(1, Chat.MarkRead(AgentA, topic.Id, 1).Value);
        Assert.AreEqual(0, Chat.MarkRead(AgentA, topic.Id, 999).Value);
        Assert.AreEqual(0, Chat.MarkRead(AgentA, topic.Id, 1).Value);
        Assert.AreEqual(2, Observer.Read.Count, "the last call changed nothing");
        Assert.AreEqual(2, Total(Chat, AgentB), "reading counts for the reader only");

        _ = Send(Owner, topic.Id);
        Assert.AreEqual(1, Total(Chat, AgentA));
        Assert.AreEqual(0, Total(Start(), Owner));
    }

    [TestMethod]
    public void Deleting_removes_everything_from_ILP_and_can_be_repeated()
    {
        var topic = Topics.Add(Owner);
        for (var i = 0; i < 51; i++)
        {
            _ = Send(Owner, topic.Id);
        }

        Topics.Close(topic.Id);
        CollectionAssert.AreEqual(new[] { topic.Id }, Chat.GetObsolete().ToArray());
        Assert.IsTrue(Chat.DeleteConversation(topic.Id));
        Assert.IsTrue(Chat.DeleteConversation(topic.Id));
        Assert.IsFalse(Ilp.TryGetState($"Emt/Chat/Conversations/{topic.Id}", out _));
        Assert.AreEqual(0, Start().Count);
        Assert.AreEqual(0, Chat.GetObsolete().Count);
    }

    [TestMethod]
    public void Sending_while_the_topic_is_closed_and_deleted_never_brings_the_conversation_back()
    {
        for (var round = 0; round < 50; round++)
        {
            var topic = Topics.Add(Owner);
            _ = Send(Owner, topic.Id);
            var sending = Task.Run(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    _ = Chat.Send(AgentA, topic.Id, Guid.NewGuid(), "x");
                }
            });
            Topics.Close(topic.Id);
            Assert.IsTrue(Chat.DeleteConversation(topic.Id));
            sending.Wait();
            Assert.IsFalse(Chat.TryGetConversation(topic.Id, out _));
        }
    }

    [TestMethod]
    public void Small_numbers_that_come_back_as_ints_are_read_and_can_be_changed()
    {
        Clock.UtcNowMs = 5;
        var topic = Topics.Add(Owner);
        _ = Send(Owner, topic.Id);
        Ilp.TurnLongsIntoInts($"Emt/Chat/Conversations/{topic.Id}");

        Chat = Start();
        Assert.AreEqual(1, Total(Chat, AgentA));
        Assert.AreEqual(2, Send(AgentA, topic.Id).Seq);
        Assert.AreEqual(2, Start().GetMessages(Owner, topic.Id, null).Value!.Messages.Count);
    }

    [TestMethod]
    public void A_broken_conversation_is_skipped_and_does_not_stop_the_start()
    {
        var broken = Topics.Add(Owner);
        var good = Topics.Add(Owner);
        _ = Send(Owner, broken.Id);
        _ = Send(Owner, good.Id);
        Ilp.Set($"Emt/Chat/Conversations/{broken.Id}/Messages/0", new StringState("{ no json"));

        Chat = Start();
        Assert.AreEqual(1, Chat.Count);
        Assert.AreEqual(1, Send(Owner, broken.Id, "again").Seq, "the unreadable one is replaced");
        Assert.AreEqual(2, Start().Count);
    }
}
