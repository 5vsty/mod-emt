using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Messages;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Notifications.Notifications;
using FSDEV.MOD.Notifications.Notifications_Client;
using System.Diagnostics.CodeAnalysis;
using NotificationConstants = FSDEV.MOD.Notifications.Notifications.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>
/// Writes the notifications of EMT with the client of the Notifications module. The client is created when it is first needed and again
/// after a failure, so EMT starts and works without the Notifications module (NFR-07). A notification is only created if the Notifications
/// module can show it to its recipient alone; an older module would show it to everybody (FR-47).
/// </summary>
public class IlpNotificationPublisher : INotificationPublisher
{
    private const string LOG_PREFIX = $"[{nameof(IlpNotificationPublisher)}]";
    private const string TYPE_PREFIX = "EMT_NOTIF_";
    private const string INSTRUCTIONS_KEY = "EMT_NOTIFICATION_INSTRUCTIONS";
    private const string OPEN_KEY = "OPEN";
    private const string OPEN_LABEL = "EMT_NOTIFICATION_OPEN";
    internal const string CREATE_TICKET_KEY = "CREATE_TICKET";
    private const string CREATE_TICKET_LABEL = "EMT_NOTIFICATION_CREATE_TICKET";
    private const string SEVERITY_INFO = "INFO";
    private const string SEVERITY_WARNING = "WARN";
    private const string SEVERITY_ERROR = "ERR";

    /// <summary>The type of the new errors of the severity "Critical", which no longer exists (FEATURE-2026-008, 1.9; new errors of that severity are errors).</summary>
    internal const string LEGACY_CRITICAL_TYPE = $"{TYPE_PREFIX}{NotificationKinds.NEW_ERROR}_CRITICAL";

    private static readonly string[] LegacyKinds = ["ASSIGNED", "ASSIGNEE_CHANGED", "STATUS_CHANGED", "NOTE_ADDED", "SEVERITY_CHANGED"];
    private static readonly string[] CustomFieldNames = ["ErrorNumber", "ErrorCode", "CodeTitle", "CodeTitle_de", "CodeTitle_en", "LocationPath", "ActorName", "Detail", "Detail_de", "Detail_en", "Severity", NotificationFields.ERROR_STATUS_KEY, NotificationFields.TICKET_NUMBER_KEY, NotificationFields.TICKET_STATUS_KEY];

    private readonly IClientController Ilp;
    private readonly string ApplicationName;
    private readonly Guid FacilityId;
    private readonly object ClientLock = new();
    private readonly HashSet<string> KnownTypes = [];

    /// <summary>Types whose stored buttons are read again by <see cref="CheckStoredButtons"/>, with the number of checks so far (D-01). Not cleared with the client: it is about ILP.</summary>
    private readonly Dictionary<string, int> ButtonsToCheck = [];

    internal const int MAX_BUTTON_CHECKS = 30;

    private Notifications_Client? Client;

    /// <summary>true while the buttons of the existing types are registered on the current client: a new client (after a failure) knows no action.</summary>
    private bool TypesRegistered;

    public IlpNotificationPublisher(IClientController ilp, string applicationName, Guid facilityId)
    {
        Ilp = ilp;
        ApplicationName = applicationName;
        FacilityId = facilityId;
    }

    /// <summary>Called with the user and the error when a recipient pressed "Open": the page of the user opens the error.</summary>
    public Action<Guid, Guid>? OpenRequested { get; set; }

    /// <summary>Called with the user and the error when a recipient pressed "Create ticket" (FEATURE-2026-008, 1.6): the page of the user opens the ticket draft of the error.</summary>
    public Action<Guid, Guid>? TicketRequested { get; set; }

    /// <summary>
    /// Where the work of a pressed button runs. The ILP client calls the buttons on its own main thread, the one that applies the changes of the
    /// server; a change request sent from there waits for that thread and never returns, and EMT could not write to ILP any more. So the work is
    /// handed to the thread pool; tests run it inline.
    /// </summary>
    public Action<Action> Background { get; set; } = job => _ = Task.Run(job);

    public bool TryPublish(ErrorRecord error, NotificationMessage message, string actorName, [NotNullWhen(true)] out string? notificationId)
    {
        notificationId = null;

        if (!TryGetClient(out var client))
        {
            return false;
        }

        if (!client.SupportsRecipients)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The Notifications module does not support recipients, no notification is created");
            return false;
        }

        var typeIdentifier = GetTypeIdentifier(message.Kind, error.Severity);
        if (!TryEnsureType(client, typeIdentifier, message.Kind, error.Severity))
        {
            return false;
        }

        var customFields = BuildCustomFields(error, message, actorName);

        if (!client.TryCreateNotification(typeIdentifier, error.Id, FacilityId, message.UserId, customFields, out var id))
        {
            ResetClient();
            return false;
        }

        notificationId = id.ToString();
        return true;
    }

    /// <summary>The custom fields of a new notification: what the notification shows, and the fields that follow the error (<see cref="NotificationFields"/>), so it is complete from the start. All text.</summary>
    internal static Dictionary<string, object> BuildCustomFields(ErrorRecord error, NotificationMessage message, string actorName)
    {
        var fields = NotificationFields.Of(error, message.TicketStatus);
        return new Dictionary<string, object>
        {
            ["ErrorNumber"] = error.ErrorNumber,
            ["ErrorCode"] = error.ErrorCode,
            ["CodeTitle"] = error.CodeTitle,
            ["CodeTitle_de"] = error.CodeTitle,
            ["CodeTitle_en"] = error.CodeTitle,
            ["LocationPath"] = GetLocationText(error),
            ["ActorName"] = actorName,
            ["Detail"] = message.Detail,
            ["Detail_de"] = message.Detail,
            ["Detail_en"] = message.Detail,
            ["Severity"] = error.Severity.ToWire(),
            [NotificationFields.ERROR_STATUS_KEY] = fields.ErrorStatus,
            [NotificationFields.TICKET_NUMBER_KEY] = fields.TicketNumber,
            [NotificationFields.TICKET_STATUS_KEY] = fields.TicketStatus,
        };
    }

    public bool TryUpdateFields(string notificationId, NotificationFields fields)
    {
        if (!Guid.TryParse(notificationId, out var id) || !TryGetClient(out var client))
        {
            return false;
        }

        // not active any more (archived, removed): nothing to update, and not a failure of the client
        if (!Ilp.TryGetState($"{NotificationConstants.Ilp.Paths.NOTIFICATIONS}/{notificationId}", out _))
        {
            return false;
        }

        return client.TryUpdateCustomFields(id, fields.ToDictionary());
    }

    public bool TryGetRecipient(string notificationId, out Guid recipientUserId)
    {
        recipientUserId = Guid.Empty;
        return Ilp.TryGetState($"{NotificationConstants.Ilp.Paths.NOTIFICATIONS}/{notificationId}/{NotificationConstants.RECIPIENT_USER_ID}", out var state)
            && state is StringState text
            && Guid.TryParse(text.Value, out recipientUserId);
    }

    /// <summary>
    /// The text of the custom field "LocationPath": for an error with a workstation "Code \u00b7 Name" and, when the workstation is placed on the drawing,
    /// " \u00b7 Hall / Floor" (FEATURE-2026-006, FR-06); otherwise the location path as before. The translation templates stay as they are.
    /// </summary>
    internal static string GetLocationText(ErrorRecord error)
    {
        var workstation = error.GetWorkstationText();
        if (workstation.Length > 0)
        {
            return error.LocationPath.Length == 0 ? workstation : $"{workstation} \u00b7 {error.LocationPath}";
        }

        return error.LocationPath.Length == 0 ? "-" : error.LocationPath;
    }

    /// <summary>
    /// Gives the buttons of every notification type of EMT that already exists (created by an earlier run) their actions again. The actions only live
    /// in the memory of the application that owns them, so after a restart a click on a notification did nothing until a new notification of the same
    /// type happened to be created. Called when EMT starts; false when the Notifications module is not there yet (it is tried again).
    /// </summary>
    public bool TryRegisterExistingTypes()
    {
        if (!TryGetClient(out var client))
        {
            return false;
        }

        lock (ClientLock)
        {
            var identifiers = new List<string>();
            foreach (var severity in Enum.GetValues<Severity>())
            {
                identifiers.Add(GetTypeIdentifier(NotificationKinds.NEW_ERROR, severity));
            }

            // the type of the severity "Critical" that FEATURE-2026-008 removed: its notifications are still there and opened
            identifiers.Add(LEGACY_CRITICAL_TYPE);

            // the types of the notifications of earlier versions (assigned, status, note, severity) still have notifications that people open (their buttons work, FEATURE-2026-007 creates no new ones)
            foreach (var kind in LegacyKinds)
            {
                identifiers.Add(GetTypeIdentifier(kind, Severity.Info));
            }

            var registered = 0;
            foreach (var identifier in identifiers.Distinct())
            {
                if (client.NotificationTypeExists(identifier))
                {
                    RewriteStoredButtonsAndRemember(identifier);
                    client.TryRegisterButtons(identifier, CreateButtons(identifier));
                    _ = KnownTypes.Add(identifier);
                    registered++;
                }
            }

            Logging.Log(LogLevel.Info, $"{LOG_PREFIX} The buttons of {registered} existing notification types are active");
            TypesRegistered = true;
            return true;
        }
    }

    /// <summary>
    /// false when the buttons of the existing types must be registered (again): at the start, and after the client was dropped because a call failed;
    /// the new client has no action, so a click on an older notification would do nothing (FEATURE-2026-007 critic round 2).
    /// </summary>
    public bool ExistingTypesRegistered
    {
        get
        {
            lock (ClientLock)
            {
                return TypesRegistered && Client is not null;
            }
        }
    }

    public bool TryArchive(string notificationId)
    {
        if (!Guid.TryParse(notificationId, out var id) || !TryGetClient(out var client))
        {
            return false;
        }

        // a notification that is not active any more (archived, or removed by an administrator) is done: it must not stay in the list of the error
        if (!Ilp.TryGetState($"{NotificationConstants.Ilp.Paths.NOTIFICATIONS}/{notificationId}", out _))
        {
            Logging.Log(LogLevel.Debug, $"{LOG_PREFIX} Notification {notificationId} is not active any more, nothing to archive");
            return true;
        }

        if (client.TryArchiveNotification(id))
        {
            return true;
        }

        ResetClient();
        return false;
    }

    /// <summary>The type of a kind; a new error has one type for each severity, so the notification shows the icon of the severity.</summary>
    internal static string GetTypeIdentifier(string kind, Severity severity) =>
        kind == NotificationKinds.NEW_ERROR ? $"{TYPE_PREFIX}{kind}_{severity.ToString().ToUpperInvariant()}" : TYPE_PREFIX + kind;

    private bool TryGetClient([NotNullWhen(true)] out Notifications_Client? client)
    {
        lock (ClientLock)
        {
            if (Client is null)
            {
                // skipInitialCleanUp: EMT must not clean up the notifications of other modules
                if (!Notifications_Client.TryCreateNotificationClient(ApplicationName, Ilp, out var created, true))
                {
                    Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The Notifications module is not available, no notification is created");
                    client = null;
                    return false;
                }

                Client = created;
            }

            client = Client;
            return true;
        }
    }

    private void ResetClient()
    {
        lock (ClientLock)
        {
            Client = null;
            KnownTypes.Clear();
            TypesRegistered = false;
        }
    }

    private bool TryEnsureType(Notifications_Client client, string identifier, string kind, Severity severity)
    {
        lock (ClientLock)
        {
            // the type can be deleted while EMT runs (an administrator, a reset of the site): it is looked at every time, the registered buttons are remembered
            var exists = client.NotificationTypeExists(identifier);
            if (exists && KnownTypes.Contains(identifier))
            {
                return true;
            }

            var buttons = CreateButtons(identifier);

            if (!exists)
            {
                var customFields = CustomFieldNames.ToDictionary(name => name, _ => (object)string.Empty);
                if (!client.TryCreateNotificationType(identifier, TYPE_PREFIX + kind, INSTRUCTIONS_KEY, ToSeverityLevel(kind, severity), customFields, buttons))
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The notification type {identifier} could not be created");
                    return false;
                }
            }
            else
            {
                // the type of an earlier run: the actions of its buttons are only known to the application that is running now, and it may still store the OK button of an earlier version
                RewriteStoredButtonsAndRemember(identifier);
                client.TryRegisterButtons(identifier, buttons);
            }

            _ = KnownTypes.Add(identifier);
            return true;
        }
    }

    /// <summary>
    /// The buttons of a type: Open for every type; a type of the new errors also "Create ticket" (FEATURE-2026-008, 1.6, the action column of the notification table).
    /// The Notifications module shows the buttons of the type, so they are the same for every notification of it.
    /// </summary>
    internal List<ActionButton> CreateButtons(string identifier) => IsNewErrorType(identifier)
        ? [new(OPEN_KEY, OPEN_LABEL, HandleOpen), new(CREATE_TICKET_KEY, CREATE_TICKET_LABEL, HandleCreateTicket)]
        : [new(OPEN_KEY, OPEN_LABEL, HandleOpen)];

    /// <summary>true for the types of the new errors, of every severity (also the one of "Critical", which no longer exists).</summary>
    internal static bool IsNewErrorType(string identifier) => identifier.StartsWith($"{TYPE_PREFIX}{NotificationKinds.NEW_ERROR}_", StringComparison.Ordinal);

    /// <summary>
    /// A notification type that an earlier version created stores the buttons Open and OK; the Notifications module shows what is stored, so the OK button would still be there
    /// (FEATURE-2026-007 FR-B2: a notification is not hidden by reading it). The stored buttons are rewritten to Open only, in the format of the Notifications client:
    /// the entry of the type (NOTIFICATION_TYPES_JSON/identifier) gets a new list of buttons and only that entry is sent, as the Notifications module changes a type
    /// (SeverityLevelMessageHandler); id, message, instructions, severity, notes and custom fields stay. Nothing is written when the stored buttons are the right ones,
    /// so a start without a change writes nothing. <paramref name="written"/> tells that a change request was sent: whether it reached the type is only seen by reading
    /// it again later (<see cref="CheckStoredButtons"/>). A failure is only logged: the notification works, it just shows the old button.
    /// </summary>
    internal bool TryRewriteStoredButtons(string identifier) => TryRewriteStoredButtons(identifier, out _);

    internal bool TryRewriteStoredButtons(string identifier, out bool written)
    {
        written = false;

        // FEATURE-2026-007 D-01: the whole types dictionary was sent before. After the rewrite of the WARNING type the rewrite of the ERROR type, sent right after it
        // from the same start, did not reach ILP (the type kept OPEN + OK). The entry of the one type is sent now, and the result is checked again in the background.
        var typePath = $"{NotificationConstants.Ilp.Paths.NOTIFICATION_TYPES_JSON}/{identifier}";
        if (!Ilp.TryGetState(typePath, out var typeState) || typeState is not DictionaryState<StringState, IBaseState> typeDict || !typeDict.TryGetList(NotificationConstants.NotificationType.BUTTONS, out var stored))
        {
            return false;
        }

        var wanted = CreateButtons(identifier);
        var storedButtons = new List<Button>();
        foreach (var state in stored)
        {
            if (Button.TryParseFromIlp(state, out var button, out _))
            {
                storedButtons.Add(button);
            }
        }

        if (stored.Count == wanted.Count && storedButtons.Count == wanted.Count && storedButtons.Zip(wanted).All(pair => pair.First.Key == pair.Second.Key && pair.First.Label == pair.Second.Label))
        {
            return true;
        }

        var buttonsState = new ListState<IBaseState>(NotificationConstants.NotificationType.BUTTONS);
        foreach (var button in wanted)
        {
            buttonsState.Add(button.ToState());
        }

        // only the list of buttons of the entry is replaced, the other fields of the type stay as they are
        typeDict[new StringState(NotificationConstants.NotificationType.BUTTONS)] = buttonsState;
        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.ChangeState(typeDict);
        var result = Ilp.SendChangeRequest(changeRequest);
        written = true;
        if (result != ExecutionResponse.SUCCEEDED)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The stored buttons of notification type {identifier} could not be rewritten: {result}");
            return false;
        }

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX} The stored buttons of notification type {identifier} were rewritten to {string.Join(", ", wanted.Select(button => button.Key))}");
        return true;
    }

    /// <summary>Rewrites the stored buttons and remembers the type when the result must be read again: a write was sent, or it failed.</summary>
    internal void RewriteStoredButtonsAndRemember(string identifier)
    {
        if (!TryRewriteStoredButtons(identifier, out var written) || written)
        {
            _ = ButtonsToCheck.TryAdd(identifier, 0);
        }
    }

    /// <summary>true while a type is remembered whose stored buttons were written (or could not be written) and are not seen as Open only yet.</summary>
    public bool HasButtonsToCheck
    {
        get
        {
            lock (ClientLock)
            {
                return ButtonsToCheck.Count > 0;
            }
        }
    }

    /// <summary>
    /// Reads the stored buttons of the remembered types again (called by the background loop of EMT, every 10 s while there is one): a type that stores Open only is done;
    /// one that does not is written again. After <see cref="MAX_BUTTON_CHECKS"/> checks the type is given up with an error in the log, so a type that cannot be written
    /// is not written every 10 s for ever.
    /// </summary>
    public void CheckStoredButtons()
    {
        lock (ClientLock)
        {
            foreach (var identifier in ButtonsToCheck.Keys.ToList())
            {
                // a check that throws (ILP or its connection failed) counts as a check that did not work, so the type is still given up after the last check (CR-01)
                bool stored;
                bool written;
                try
                {
                    stored = TryRewriteStoredButtons(identifier, out written);
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Warning, exception, $"{LOG_PREFIX} The check of the stored buttons of notification type {identifier} failed");
                    stored = false;
                    written = false;
                }

                if (stored && !written)
                {
                    _ = ButtonsToCheck.Remove(identifier);
                    Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Notification type {identifier} stores the Open button only");
                    continue;
                }

                var checks = ButtonsToCheck[identifier] + 1;
                if (checks >= MAX_BUTTON_CHECKS)
                {
                    _ = ButtonsToCheck.Remove(identifier);
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The stored buttons of notification type {identifier} are still not the wanted ones after {checks} checks, given up");
                    continue;
                }

                ButtonsToCheck[identifier] = checks;
            }
        }
    }

    /// <summary>
    /// "Open" (also what a click on the row presses, config ActiveNotifications.RowClickButton) asks the page of the recipient to open the error. The
    /// notification stays where it is (FEATURE-2026-007: it is archived when the error ends, not when it is read). Nobody can open an error with the notification of somebody else.
    /// </summary>
    public void HandleOpen(Guid userId, Notification notification)
    {
        if (notification.RecipientUserId != userId)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} User {userId} pressed Open on a notification of another user, ignored");
            return;
        }

        Background(() =>
        {
            try
            {
                OpenRequested?.Invoke(userId, notification.ReferencedId);
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Opening the error of notification {notification.Id} failed");
            }
        });
    }

    /// <summary>
    /// "Create ticket" (FEATURE-2026-008, 1.6) asks the page of the recipient to open the ticket draft of the error; the page asks for the detail of the error first, so whether
    /// the user may create a ticket (and whether the error still needs one) is decided there as for the button of the detail. Nobody can use the notification of somebody else.
    /// </summary>
    public void HandleCreateTicket(Guid userId, Notification notification)
    {
        if (notification.RecipientUserId != userId)
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} User {userId} pressed Create ticket on a notification of another user, ignored");
            return;
        }

        Background(() =>
        {
            try
            {
                TicketRequested?.Invoke(userId, notification.ReferencedId);
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Creating the ticket of notification {notification.Id} failed");
            }
        });
    }

    private static string ToSeverityLevel(string kind, Severity severity)
    {
        if (kind != NotificationKinds.NEW_ERROR)
        {
            return SEVERITY_INFO;
        }

        return severity switch
        {
            Severity.Info => SEVERITY_INFO,
            Severity.Warning => SEVERITY_WARNING,
            _ => SEVERITY_ERROR,
        };
    }
}
