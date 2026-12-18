using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt.ModuleConfig;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Notifications;
using Newtonsoft.Json.Linq;
using System.Diagnostics.CodeAnalysis;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Test;

internal class FakeNotificationPublisher : INotificationPublisher
{
    public List<(Guid ErrorId, NotificationMessage Message, string Actor, string Id)> Published { get; } = [];
    public List<string> Archived { get; } = [];
    public bool FailPublish { get; set; }
    public bool FailArchive { get; set; }
    public bool ThrowOnPublish { get; set; }

    public bool TryPublish(ErrorRecord error, NotificationMessage message, string actorName, [NotNullWhen(true)] out string? notificationId)
    {
        if (ThrowOnPublish)
        {
            throw new InvalidOperationException("the Notifications module is broken");
        }

        notificationId = null;
        if (FailPublish)
        {
            return false;
        }

        notificationId = Guid.NewGuid().ToString();
        Published.Add((error.Id, message, actorName, notificationId));
        return true;
    }

    public bool TryArchive(string notificationId)
    {
        if (FailArchive)
        {
            return false;
        }

        Archived.Add(notificationId);
        return true;
    }

    public List<(Guid UserId, string Kind, string Detail)> To(Guid errorId) => Published.Where(p => p.ErrorId == errorId).Select(p => (p.Message.UserId, p.Message.Kind, p.Message.Detail)).ToList();
}

[TestClass]
public class NotificationTests
{
    // anna and chris report; ben and gil manage errors (gil is the technician in the scenarios); hana has all permissions

    private static NotificationObserver Attach(TestEnvironment env, FakeNotificationPublisher publisher, bool inline = true, CancellationToken token = default)
    {
        var observer = new NotificationObserver(publisher, env.Errors, env.Permissions.HasPermission, () => env.Permissions.GetUsersWithPermission(Constants.Permissions.MANAGE_ERRORS), token, inline);
        env.Errors.AddObserver(observer);
        return observer;
    }

    private static ErrorRecord Reload(TestEnvironment env, Guid errorId)
    {
        Assert.IsTrue(env.Index.TryGet(errorId, out var error));
        return error;
    }

    private static string[] Ids(ErrorRecord error) => error.NotificationId.Split(';', StringSplitOptions.RemoveEmptyEntries);

    [TestMethod]
    public void UT_NTF_01_A_new_error_creates_one_notification_for_each_manager_and_none_for_the_reporter()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);

        var created = env.Submit(TestEnvironment.Anna);

        var sent = publisher.To(created.Id);
        CollectionAssert.AreEquivalent(new[] { TestEnvironment.Ben, TestEnvironment.Gil, TestEnvironment.Hana }, sent.Select(s => s.UserId).ToArray());
        Assert.IsTrue(sent.All(s => s.Kind == NotificationKinds.NEW_ERROR));
        Assert.IsTrue(publisher.Published.All(p => p.Actor == "anna"));
        var error = Reload(env, created.Id);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, error.NotificationState);
        CollectionAssert.AreEquivalent(publisher.Published.Select(p => p.Id).ToArray(), Ids(error), "all ids are kept");
        Assert.AreEqual(created.Version, error.Version, "the notifications are no change of the error");
        Assert.AreEqual(created.Events.Count, error.Events.Count, "no event in the timeline");
        Assert.AreEqual(error.NotificationId, env.Store.Records[created.Id].NotificationId, "written to the store");
    }

    [TestMethod]
    public void UT_NTF_02_A_reporter_who_is_a_manager_is_not_told_about_the_own_report()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);

        var created = env.Submit(TestEnvironment.Hana);

        CollectionAssert.AreEquivalent(new[] { TestEnvironment.Ben, TestEnvironment.Gil }, publisher.To(created.Id).Select(s => s.UserId).ToArray());
    }

    [TestMethod]
    public void UT_NTF_03_Only_a_new_error_is_told_nothing_that_happens_to_it_afterwards_creates_a_notification()
    {
        var env = new TestEnvironment();
        var created = env.Submit(TestEnvironment.Anna);
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);

        // the ticket is linked, changes its status and is opened again: nobody is told
        var ticket = Guid.NewGuid();
        Assert.IsTrue(env.Errors.ApplyTicket(created.Id, new TicketSnapshot(ticket, "TI00000001", TicketStatuses.OPEN, TestEnvironment.Gil, false)));
        env.TicketStatuses[ticket] = TicketStatuses.IN_PROGRESS;
        env.Errors.RefreshTicket(ticket);

        Assert.AreEqual(0, publisher.Published.Count);
        Assert.AreEqual(0, publisher.Archived.Count, "the error is still active, its notifications stay");
        Assert.AreEqual(0, NotificationRecipients.Resolve(Reload(env, created.Id), ErrorChangeType.Updated, env.Permissions.HasPermission, () => [TestEnvironment.Ben]).Count);
        Assert.AreEqual(0, NotificationRecipients.Resolve(Reload(env, created.Id), ErrorChangeType.Refreshed, env.Permissions.HasPermission, () => [TestEnvironment.Ben]).Count);
    }

    [TestMethod]
    public void UT_NTF_04_The_notification_of_a_new_error_has_no_text_of_a_status_and_an_empty_detail()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);

        _ = env.Submit(TestEnvironment.Anna);

        Assert.IsTrue(publisher.Published.All(p => p.Message.Kind == NotificationKinds.NEW_ERROR && p.Message.Detail.Length == 0));
        Assert.AreEqual(0, publisher.Archived.Count, "nothing is archived while the error is active, also not when a manager has read the notification");
    }

    [TestMethod]
    public void UT_NTF_06_A_cancelled_error_moves_all_its_notifications_and_tells_nobody()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);
        var created = env.Submit(TestEnvironment.Anna);
        var earlier = Ids(Reload(env, created.Id));
        Assert.AreEqual(3, earlier.Length);

        var result = env.Errors.Cancel(TestEnvironment.Anna, created.Id, created.Version, null);
        Assert.IsTrue(result.Successful, result.Reason);

        CollectionAssert.AreEquivalent(earlier, publisher.Archived.ToArray(), "the notifications are in the history");
        Assert.AreEqual(3, publisher.Published.Count, "no notification of the cancellation");
        var error = Reload(env, created.Id);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ARCHIVED, error.NotificationState);
        Assert.AreEqual(0, Ids(error).Length);
    }

    [TestMethod]
    public void UT_NTF_30_Acknowledge_all_moves_the_notifications_of_the_closed_errors_and_tells_nobody()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);
        var created = env.Submit(TestEnvironment.Anna);
        var earlier = Ids(Reload(env, created.Id));

        var result = env.Errors.AcknowledgeAll(TestEnvironment.Anna);
        Assert.IsTrue(result.Successful, result.Reason);

        CollectionAssert.AreEquivalent(earlier, publisher.Archived.ToArray(), "the notifications are in the history, as after a cancel");
        Assert.AreEqual(earlier.Length, publisher.Published.Count, "no notification of the closing");
    }

    [TestMethod]
    public void UT_NTF_07_Every_way_to_end_an_error_moves_its_notifications_resolve_by_a_manager_and_ticket_done_or_gone()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);
        var byManager = env.Submit(TestEnvironment.Anna);
        var byTicket = env.Submit(TestEnvironment.Anna);
        var byGone = env.Submit(TestEnvironment.Anna);
        var gone = Guid.NewGuid();
        Assert.IsTrue(env.Errors.ApplyTicket(byGone.Id, new TicketSnapshot(gone, "TI00000003", TicketStatuses.OPEN, null, false)));
        Assert.AreEqual(0, publisher.Archived.Count, "a ticket that is opened does not end the error");
        var all = new[] { byManager, byTicket, byGone }.Select(e => Ids(Reload(env, e.Id))).ToList();

        Assert.IsTrue(env.Errors.Resolve(TestEnvironment.Ben, byManager.Id, byManager.Version, null).Successful);
        Assert.IsTrue(env.Errors.ApplyTicket(byTicket.Id, new TicketSnapshot(Guid.NewGuid(), "TI00000002", TicketStatuses.DONE, null, false)));
        Assert.IsTrue(env.Errors.ApplyTicketGone(byGone.Id, gone, "TI00000003"));

        CollectionAssert.AreEquivalent(all.SelectMany(ids => ids).ToArray(), publisher.Archived.ToArray());
        Assert.AreEqual(9, publisher.Published.Count, "nothing new was created");
        foreach (var error in new[] { byManager, byTicket, byGone })
        {
            Assert.AreEqual(ErrorRecord.NOTIFICATION_ARCHIVED, Reload(env, error.Id).NotificationState);
        }
    }

    [TestMethod]
    public void UT_NTF_08_A_failing_publisher_never_fails_the_report_and_the_error_is_marked()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher { FailPublish = true };
        _ = Attach(env, publisher);

        var created = env.Submit(TestEnvironment.Anna);

        Assert.AreEqual(ErrorStatus.New, created.Status);
        var error = Reload(env, created.Id);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_FAILED, error.NotificationState);
        Assert.AreEqual(0, Ids(error).Length);
    }

    [TestMethod]
    public void UT_NTF_09_A_publisher_that_throws_never_fails_the_report()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher { ThrowOnPublish = true };
        _ = Attach(env, publisher);

        var created = env.Submit(TestEnvironment.Anna);

        Assert.IsTrue(env.Store.Records.ContainsKey(created.Id));
        Assert.AreEqual(ErrorRecord.NOTIFICATION_NONE, Reload(env, created.Id).NotificationState);
    }

    [TestMethod]
    public void UT_NTF_10_A_notification_that_cannot_be_moved_stays_active()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);
        var created = env.Submit(TestEnvironment.Anna);
        var earlier = Ids(Reload(env, created.Id));
        publisher.FailArchive = true;

        _ = env.Errors.Cancel(TestEnvironment.Anna, created.Id, created.Version, "Pressed by mistake");

        var kept = Ids(Reload(env, created.Id));
        CollectionAssert.AreEquivalent(earlier, kept, "still in the list");
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, Reload(env, created.Id).NotificationState);
    }

    [TestMethod]
    public void UT_NTF_12_Somebody_who_lost_the_permission_is_not_told_about_a_new_error()
    {
        var env = new TestEnvironment();
        _ = env.Source.Granted[Constants.Permissions.MANAGE_ERRORS].Remove(TestEnvironment.Gil);
        var publisher = new FakeNotificationPublisher();
        _ = Attach(env, publisher);

        var created = env.Submit(TestEnvironment.Anna);

        CollectionAssert.AreEquivalent(new[] { TestEnvironment.Ben, TestEnvironment.Hana }, publisher.To(created.Id).Select(s => s.UserId).ToArray());
    }

    [TestMethod]
    public void UT_NTF_13_The_background_queue_keeps_the_order_of_the_changes()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        using var stop = new CancellationTokenSource();
        _ = Attach(env, publisher, false, stop.Token);

        var created = env.Submit(TestEnvironment.Anna);
        _ = env.Errors.Cancel(TestEnvironment.Anna, created.Id, created.Version, "Pressed by mistake");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && (publisher.Published.Count < 3 || publisher.Archived.Count < 3))
        {
            Thread.Sleep(20);
        }

        stop.Cancel();
        Assert.AreEqual(3, publisher.Published.Count, "3 for the new error, none for the cancellation");
        Assert.AreEqual(3, publisher.Archived.Count, "created first, then archived because the error ended");
        Assert.AreEqual(NotificationKinds.NEW_ERROR, publisher.Published[0].Message.Kind);
    }

    [TestMethod]
    public void UT_NTF_15_A_new_error_has_a_type_for_each_severity()
    {
        Assert.AreEqual("EMT_NOTIF_NEW_ERROR_ERROR", IlpNotificationPublisher.GetTypeIdentifier(NotificationKinds.NEW_ERROR, Severity.Error));
        Assert.AreEqual("EMT_NOTIF_NEW_ERROR_CRITICAL", IlpNotificationPublisher.LEGACY_CRITICAL_TYPE, "the type of the removed severity Critical (FEATURE-2026-008), still registered at the start");
        Assert.AreEqual("EMT_NOTIF_NEW_ERROR_INFO", IlpNotificationPublisher.GetTypeIdentifier(NotificationKinds.NEW_ERROR, Severity.Info));
    }

    [TestMethod]
    public void UT_NTF_20_A_notification_whose_archiving_failed_is_archived_by_the_next_sweep()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        var observer = Attach(env, publisher);
        var created = env.Submit(TestEnvironment.Anna);
        var ids = Ids(Reload(env, created.Id));
        publisher.FailArchive = true;

        Assert.IsTrue(env.Errors.Resolve(TestEnvironment.Ben, created.Id, created.Version, null).Successful);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, Reload(env, created.Id).NotificationState, "the Notifications module was down");
        Assert.AreEqual(0, publisher.Archived.Count);

        observer.SweepEnded();
        Assert.AreEqual(0, publisher.Archived.Count, "still down");
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, Reload(env, created.Id).NotificationState);

        publisher.FailArchive = false;
        observer.SweepEnded();

        CollectionAssert.AreEquivalent(ids, publisher.Archived, "one for each manager");
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ARCHIVED, Reload(env, created.Id).NotificationState);
        Assert.AreEqual(string.Empty, Reload(env, created.Id).NotificationId);
    }

    [TestMethod]
    public void UT_NTF_21_The_sweep_archives_the_notifications_of_an_error_that_ended_before_this_version_and_leaves_active_errors_alone()
    {
        var env = new TestEnvironment();
        var publisher = new FakeNotificationPublisher();
        var observer = Attach(env, publisher);
        var legacy = env.Submit(TestEnvironment.Anna);
        var active = env.Submit(TestEnvironment.Anna);
        _ = env.SetLegacyStatus(Reload(env, legacy.Id), ErrorStatus.Resolved);
        var legacyIds = Ids(Reload(env, legacy.Id));
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, Reload(env, legacy.Id).NotificationState, "a legacy resolved error still has active notifications");

        observer.SweepEnded();

        CollectionAssert.AreEquivalent(legacyIds, publisher.Archived);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ARCHIVED, Reload(env, legacy.Id).NotificationState);
        Assert.AreEqual(ErrorRecord.NOTIFICATION_ACTIVE, Reload(env, active.Id).NotificationState, "an active error keeps its notifications");

        observer.SweepEnded();
        Assert.AreEqual(legacyIds.Length, publisher.Archived.Count, "nothing is archived twice");
    }

    private static List<string> ChangedKeys(FakeIlp ilp) =>
        ilp.Sent.SelectMany(request => request.Changes).Select(change => (change.GetType().GetProperty("FutureState")?.GetValue(change) ?? change.GetType().GetProperty("FormerState")?.GetValue(change)) as FSDEV.ILP.Intralogistikplattform.SystemState.States.IBaseState).Where(state => state is not null).Select(state => state!.Key).ToList();

    private static FakeIlp IlpWithType(string identifier, params (string Key, string Label)[] buttons)
    {
        var ilp = new FakeIlp();
        var types = new FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates.DictionaryState<FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates.StringState, FSDEV.ILP.Intralogistikplattform.SystemState.States.IBaseState>(FSDEV.MOD.Notifications.Notifications.Constants.Ilp.Paths.NOTIFICATION_TYPES_JSON);
        types[new FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates.StringState(identifier)] = new FSDEV.MOD.Notifications.Notifications.NotificationType(Guid.NewGuid(), identifier, "EMT_NOTIF_NEW_ERROR", "EMT_NOTIFICATION_INSTRUCTIONS", "ERR", [], new Dictionary<string, object> { ["ErrorNumber"] = string.Empty }, buttons.Select(b => new FSDEV.MOD.Notifications.Notifications.Button(b.Key, b.Label)).ToList()).ToIlpState();
        ilp.Put(types);
        return ilp;
    }

    [TestMethod]
    public void UT_NTF_22_A_type_that_stores_the_ok_button_is_rewritten_to_the_open_button_only_and_nothing_else_changes()
    {
        const string identifier = "EMT_NOTIF_NEW_ERROR_ERR";
        var ilp = IlpWithType(identifier, ("OPEN", "EMT_NOTIFICATION_OPEN"), ("OK", "EMT_NOTIFICATION_OK"));
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        Assert.IsTrue(publisher.TryRewriteStoredButtons(identifier));

        Assert.AreEqual(1, ilp.Sent.Count);
        var keys = ChangedKeys(ilp);
        Assert.IsTrue(keys.Any(key => key.EndsWith("/Buttons/1/Key", StringComparison.Ordinal)), "the stored OK button is deleted");
        Assert.IsFalse(keys.Any(key => key.EndsWith("/Buttons/0/Key", StringComparison.Ordinal)), "the Open button stays as it is");
        Assert.IsTrue(keys.Where(key => key.Contains("/Buttons/", StringComparison.Ordinal) is false).All(key => key.EndsWith("/" + identifier, StringComparison.Ordinal) || key.EndsWith("notificationTypes.json", StringComparison.Ordinal) || key.EndsWith("/Buttons", StringComparison.Ordinal)),
            "id, message, instructions, severity, notes and custom fields are not touched: " + string.Join(", ", keys));
    }

    [TestMethod]
    public void UT_NTF_23_A_type_that_stores_its_buttons_is_not_written_again()
    {
        const string identifier = "EMT_NOTIF_NEW_ERROR_ERR";
        var ilp = IlpWithType(identifier, NewErrorButtons);
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        Assert.IsTrue(publisher.TryRewriteStoredButtons(identifier));
        Assert.IsTrue(publisher.TryRewriteStoredButtons(identifier));
        Assert.IsFalse(publisher.TryRewriteStoredButtons("EMT_NOTIF_NOT_THERE"));

        Assert.AreEqual(0, ilp.Sent.Count, "no write at every start");
    }

    [TestMethod]
    public void UT_NTF_24_A_failed_write_of_the_buttons_is_reported_and_does_not_throw()
    {
        const string identifier = "EMT_NOTIF_NEW_ERROR_ERR";
        var ilp = IlpWithType(identifier, ("OPEN", "EMT_NOTIFICATION_OPEN"), ("OK", "EMT_NOTIFICATION_OK"));
        ilp.Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;

        Assert.IsFalse(new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid()).TryRewriteStoredButtons(identifier));
    }

    private static readonly (string Key, string Label)[] OpenAndOk = [("OPEN", "EMT_NOTIFICATION_OPEN"), ("OK", "EMT_NOTIFICATION_OK")];
    private static readonly (string Key, string Label)[] OpenOnly = [("OPEN", "EMT_NOTIFICATION_OPEN")];

    /// <summary>The buttons of a type of the new errors since FEATURE-2026-008 (1.6).</summary>
    private static readonly (string Key, string Label)[] NewErrorButtons = [("OPEN", "EMT_NOTIFICATION_OPEN"), ("CREATE_TICKET", "EMT_NOTIFICATION_CREATE_TICKET")];

    private static FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates.DictionaryState<FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates.StringState, FSDEV.ILP.Intralogistikplattform.SystemState.States.IBaseState> TypesWith(params (string Identifier, (string Key, string Label)[] Buttons)[] types)
    {
        var dict = new FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates.DictionaryState<FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates.StringState, FSDEV.ILP.Intralogistikplattform.SystemState.States.IBaseState>(FSDEV.MOD.Notifications.Notifications.Constants.Ilp.Paths.NOTIFICATION_TYPES_JSON);
        foreach (var (identifier, buttons) in types)
        {
            dict[new FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates.StringState(identifier)] = new FSDEV.MOD.Notifications.Notifications.NotificationType(Guid.NewGuid(), identifier, "EMT_NOTIF_NEW_ERROR", "EMT_NOTIFICATION_INSTRUCTIONS", "ERR", [], new Dictionary<string, object> { ["ErrorNumber"] = string.Empty }, buttons.Select(b => new FSDEV.MOD.Notifications.Notifications.Button(b.Key, b.Label)).ToList()).ToIlpState();
        }

        return dict;
    }

    [TestMethod]
    public void UT_NTF_25_The_warning_and_the_error_type_are_each_rewritten_with_a_change_of_their_own_entry_only()
    {
        // D-01: at the start of 2026-12-11 the WARNING type was rewritten, the ERROR type sent right after it kept OPEN + OK; the whole types dictionary was sent each time
        const string warning = "EMT_NOTIF_NEW_ERROR_WARNING";
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((warning, OpenAndOk), (error, OpenAndOk)));
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        Assert.IsTrue(publisher.TryRewriteStoredButtons(warning, out var warningWritten));
        Assert.IsTrue(publisher.TryRewriteStoredButtons(error, out var errorWritten));

        Assert.IsTrue(warningWritten && errorWritten);
        Assert.AreEqual(2, ilp.Sent.Count, "one change request per type");
        var typesPath = FSDEV.MOD.Notifications.Notifications.Constants.Ilp.Paths.NOTIFICATION_TYPES_JSON;
        for (var i = 0; i < 2; i++)
        {
            var own = i == 0 ? warning : error;
            var other = i == 0 ? error : warning;
            var keys = ilp.Sent[i].Changes.Select(change => (change.GetType().GetProperty("FutureState")?.GetValue(change) ?? change.GetType().GetProperty("FormerState")?.GetValue(change)) as FSDEV.ILP.Intralogistikplattform.SystemState.States.IBaseState).Where(state => state is not null).Select(state => state!.Key).ToList();
            Assert.IsTrue(keys.Count > 0);
            Assert.IsTrue(keys.All(key => key.StartsWith($"{typesPath}/{own}/", StringComparison.Ordinal) || key == $"{typesPath}/{own}"), $"only the entry of {own} is in the request: " + string.Join(", ", keys));
            Assert.IsFalse(keys.Any(key => key.Contains(other, StringComparison.Ordinal)), $"nothing of {other}");
            Assert.IsTrue(keys.Any(key => key.EndsWith($"{own}/Buttons/1/Key", StringComparison.Ordinal)), "the OK button of the type is deleted");
        }
    }

    [TestMethod]
    public void UT_NTF_26_A_written_type_is_read_again_until_it_stores_the_open_button_only()
    {
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((error, OpenAndOk)));
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        publisher.RewriteStoredButtonsAndRemember(error);
        Assert.AreEqual(1, ilp.Sent.Count);
        Assert.IsTrue(publisher.HasButtonsToCheck, "a write was sent: it is read again later");

        // the write did not reach ILP (the fake does not apply it): the next check writes again
        publisher.CheckStoredButtons();
        Assert.AreEqual(2, ilp.Sent.Count);
        Assert.IsTrue(publisher.HasButtonsToCheck);

        // ILP stores the wanted buttons now: the check is done and writes nothing
        ilp.Put(TypesWith((error, NewErrorButtons)));
        publisher.CheckStoredButtons();
        Assert.AreEqual(2, ilp.Sent.Count);
        Assert.IsFalse(publisher.HasButtonsToCheck);

        // a type that already stores its buttons is not remembered at all
        publisher.RewriteStoredButtonsAndRemember(error);
        Assert.IsFalse(publisher.HasButtonsToCheck);
        Assert.AreEqual(2, ilp.Sent.Count);
    }

    [TestMethod]
    public void UT_NTF_27_A_type_that_cannot_be_written_is_given_up_after_the_last_check()
    {
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((error, OpenAndOk)));
        ilp.Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        publisher.RewriteStoredButtonsAndRemember(error);
        for (var i = 1; i < IlpNotificationPublisher.MAX_BUTTON_CHECKS; i++)
        {
            publisher.CheckStoredButtons();
            Assert.IsTrue(publisher.HasButtonsToCheck, $"still checked after {i} checks");
        }

        publisher.CheckStoredButtons();
        Assert.IsFalse(publisher.HasButtonsToCheck, "given up, not written every 10 s for ever");
        Assert.AreEqual(1 + IlpNotificationPublisher.MAX_BUTTON_CHECKS, ilp.Sent.Count);
    }

    [TestMethod]
    public void UT_NTF_28_A_check_of_the_stored_buttons_that_throws_counts_as_a_failed_check()
    {
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((error, OpenAndOk)));
        ilp.Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());
        publisher.RewriteStoredButtonsAndRemember(error);
        ilp.Failure = new InvalidOperationException("the connection to ILP failed");

        for (var i = 1; i < IlpNotificationPublisher.MAX_BUTTON_CHECKS; i++)
        {
            publisher.CheckStoredButtons();
            Assert.IsTrue(publisher.HasButtonsToCheck, $"still checked after {i} failed checks");
        }

        publisher.CheckStoredButtons();
        Assert.IsFalse(publisher.HasButtonsToCheck, "CR-01: a check that throws does not escape and still counts, the type is given up after the last check");
    }

    [TestMethod]
    public void UT_NTF_29_A_failing_step_of_the_background_pass_neither_throws_nor_stops_the_other_steps_or_the_next_passes()
    {
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((error, OpenAndOk)));
        ilp.Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.REJECTED_SANITY_CHECKS_FAILED;
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());
        publisher.RewriteStoredButtonsAndRemember(error);
        var sweeps = 0;
        var maintenance = new NotificationMaintenance(publisher, () =>
        {
            sweeps++;
            throw new InvalidOperationException("the sweep failed");
        });
        var start = new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);

        maintenance.RunOnce(start);
        Assert.AreEqual(2, ilp.Sent.Count, "the stored buttons are checked (and written again) in the pass");
        Assert.AreEqual(1, sweeps, "the sweep runs at the start");

        maintenance.RunOnce(start.AddSeconds(10));
        Assert.AreEqual(3, ilp.Sent.Count, "the pass after a failed sweep still checks the buttons");
        Assert.AreEqual(1, sweeps, "the sweep runs every 5 minutes, not every pass");

        ilp.Failure = new InvalidOperationException("the connection to ILP failed");
        maintenance.RunOnce(start + NotificationMaintenance.SweepInterval);
        Assert.AreEqual(2, sweeps, "a check and a registration that throw do not stop the sweep of the same pass");

        ilp.Failure = null;
        ilp.Response = FSDEV.ILP.Intralogistikplattform.SystemState.ExecutionResponse.SUCCEEDED;
        var sent = ilp.Sent.Count;
        maintenance.RunOnce(start + NotificationMaintenance.SweepInterval + TimeSpan.FromSeconds(10));
        Assert.AreEqual(sent + 1, ilp.Sent.Count, "once ILP works again the next pass writes the buttons again");
    }

    [TestMethod]
    public void UT_NTF_19_A_new_error_has_open_and_create_ticket_the_other_types_open_only()
    {
        var publisher = new IlpNotificationPublisher(new FakeIlp(), "Emt", Guid.NewGuid());

        CollectionAssert.AreEqual(new[] { "OPEN", "CREATE_TICKET" }, publisher.CreateButtons("EMT_NOTIF_NEW_ERROR_ERROR").Select(button => button.Key).ToArray(), "FEATURE-2026-008 1.6; no OK button (FEATURE-2026-007)");
        CollectionAssert.AreEqual(new[] { "OPEN", "CREATE_TICKET" }, publisher.CreateButtons(IlpNotificationPublisher.LEGACY_CRITICAL_TYPE).Select(button => button.Key).ToArray(), "the type of Critical too");
        CollectionAssert.AreEqual(new[] { "OPEN" }, publisher.CreateButtons("EMT_NOTIF_ASSIGNED").Select(button => button.Key).ToArray(), "the types of earlier versions keep Open only");
    }

    [TestMethod]
    public void UT_NTF_31_A_stored_type_of_the_new_errors_gets_create_ticket_and_a_type_of_an_earlier_version_is_not_written()
    {
        const string error = "EMT_NOTIF_NEW_ERROR_ERROR";
        const string assigned = "EMT_NOTIF_ASSIGNED";
        var ilp = new FakeIlp();
        ilp.Put(TypesWith((error, OpenOnly), (assigned, OpenOnly)));
        var publisher = new IlpNotificationPublisher(ilp, "Emt", Guid.NewGuid());

        Assert.IsTrue(publisher.TryRewriteStoredButtons(assigned, out var assignedWritten));
        Assert.IsFalse(assignedWritten, "Open only is right for that type");
        Assert.AreEqual(0, ilp.Sent.Count);

        Assert.IsTrue(publisher.TryRewriteStoredButtons(error, out var errorWritten));
        Assert.IsTrue(errorWritten);
        Assert.AreEqual(1, ilp.Sent.Count);
        var keys = ChangedKeys(ilp);
        Assert.IsTrue(keys.Any(key => key.EndsWith($"{error}/Buttons/1/Key", StringComparison.Ordinal)), "Create ticket is added: " + string.Join(", ", keys));
        Assert.IsFalse(keys.Any(key => key.Contains(assigned, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void UT_NTF_32_Create_ticket_asks_the_page_of_the_recipient_to_open_the_ticket_draft_and_nobody_else()
    {
        var errorId = Guid.NewGuid();
        var notification = FSDEV.MOD.Notifications.Notifications.Notification.CreateNewNotification("EMT_NOTIF_NEW_ERROR_ERROR", errorId, Guid.NewGuid(), TestEnvironment.Gil, "Emt", new Dictionary<string, object>());
        var asked = new List<(Guid UserId, Guid ErrorId)>();
        var opened = new List<(Guid UserId, Guid ErrorId)>();
        var jobs = new List<Action>();
        var publisher = new IlpNotificationPublisher(new FakeIlp(), "Emt", Guid.NewGuid()) { TicketRequested = (user, error) => asked.Add((user, error)), OpenRequested = (user, error) => opened.Add((user, error)), Background = jobs.Add };

        publisher.HandleCreateTicket(TestEnvironment.Ben, notification);
        Assert.AreEqual(0, jobs.Count, "a notification of somebody else is not even handed to the background");

        publisher.HandleCreateTicket(TestEnvironment.Gil, notification);
        Assert.AreEqual(0, asked.Count, "nothing on the main thread of the ILP client");
        Assert.AreEqual(1, jobs.Count);

        jobs[0]();
        CollectionAssert.AreEqual(new[] { (TestEnvironment.Gil, errorId) }, asked);
        Assert.AreEqual(0, opened.Count, "Create ticket is not Open");
    }

    [TestMethod]
    public void UT_NTF_33_The_push_to_create_a_ticket_goes_to_the_one_user_only()
    {
        var env = new TestEnvironment();
        var errorId = Guid.NewGuid();

        env.Push.SendCreateTicket(TestEnvironment.Gil, errorId);

        var sent = env.Sender.Sent.Single();
        CollectionAssert.AreEqual(new[] { TestEnvironment.Gil }, sent.Users.ToArray());
        Assert.AreEqual(errorId.ToString(), sent.Message[0].Value<string>(Constants.Frontend.Push.CREATE_TICKET));
        Assert.AreEqual(errorId.ToString(), sent.Message[0].Value<string>("ErrorId"));
    }

    [TestMethod]
    public void UT_NTF_17_The_open_button_asks_the_page_of_the_recipient_to_open_the_error_and_nobody_else()
    {
        var errorId = Guid.NewGuid();
        var notification = FSDEV.MOD.Notifications.Notifications.Notification.CreateNewNotification("EMT_NOTIF_NEW_ERROR_ERROR", errorId, Guid.NewGuid(), TestEnvironment.Gil, "Emt", new Dictionary<string, object>());
        var asked = new List<(Guid UserId, Guid ErrorId)>();
        var jobs = new List<Action>();
        var publisher = new IlpNotificationPublisher(new FakeIlp(), "Emt", Guid.NewGuid()) { OpenRequested = (user, error) => asked.Add((user, error)), Background = jobs.Add };

        publisher.HandleOpen(TestEnvironment.Ben, notification);
        Assert.AreEqual(0, jobs.Count, "a notification of somebody else is not even handed to the background");
        Assert.AreEqual(0, asked.Count, "a notification of somebody else");

        publisher.HandleOpen(TestEnvironment.Gil, notification);
        Assert.AreEqual(0, asked.Count, "the ILP client calls the button on its main thread: nothing is done there, it could never write to ILP");
        Assert.AreEqual(1, jobs.Count);

        jobs[0]();
        CollectionAssert.AreEqual(new[] { (TestEnvironment.Gil, errorId) }, asked);
    }

    [TestMethod]
    public void UT_NTF_18_The_push_to_open_an_error_goes_to_the_one_user_only()
    {
        var env = new TestEnvironment();
        var errorId = Guid.NewGuid();

        env.Push.SendOpenError(TestEnvironment.Gil, errorId);

        var sent = env.Sender.Sent.Single();
        CollectionAssert.AreEqual(new[] { TestEnvironment.Gil }, sent.Users.ToArray());
        Assert.AreEqual(errorId.ToString(), sent.Message[0].Value<string>(Constants.Frontend.Push.OPEN_ERROR));
        Assert.AreEqual(errorId.ToString(), sent.Message[0].Value<string>("ErrorId"));
    }

    private static JObject DefaultConfig() => JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ModuleConfig", "defaultModuleConfig.json")));

    private static JObject IlpConfig(JObject? notifications)
    {
        var config = new JObject { ["ModuleVersion"] = "1.0.0", ["ModuleInstanceName"] = "Emt", ["Active"] = true };
        if (notifications is not null)
        {
            config["Notifications"] = notifications;
        }

        return config;
    }

    [TestMethod]
    public void UT_NTF_16_The_notifications_are_off_unless_they_are_enabled_with_a_facility()
    {
        var facility = Guid.NewGuid();

        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(null), DefaultConfig(), out var byDefault));
        Assert.IsFalse(byDefault.NotificationsEnabled, "default");

        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(new JObject { ["Enabled"] = true, ["FacilityId"] = facility.ToString() }), DefaultConfig(), out var enabled));
        Assert.IsTrue(enabled.NotificationsEnabled);
        Assert.AreEqual(facility, enabled.NotificationsFacilityId);

        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(new JObject { ["Enabled"] = true, ["FacilityId"] = "no guid" }), DefaultConfig(), out var badFacility));
        Assert.IsFalse(badFacility.NotificationsEnabled, "enabled without a valid facility is switched off");

        Assert.IsTrue(ModuleConfig.TryCreate(Guid.NewGuid(), IlpConfig(new JObject { ["Enabled"] = false, ["FacilityId"] = facility.ToString() }), DefaultConfig(), out var off));
        Assert.IsFalse(off.NotificationsEnabled);
    }
}
