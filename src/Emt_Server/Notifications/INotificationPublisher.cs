using FSDEV.MOD.Emt.Emt.Domain;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>The channel to the Notifications module (FR-24, FR-25). Implementations never throw; a failure is a return value.</summary>
public interface INotificationPublisher
{
    /// <summary>Creates the notification of one recipient and returns its id. Fails when the Notifications module cannot keep it from everybody else (FR-47).</summary>
    bool TryPublish(ErrorRecord error, NotificationMessage message, string actorName, [NotNullWhen(true)] out string? notificationId);

    /// <summary>Moves the notification from the active list to the history.</summary>
    bool TryArchive(string notificationId);

    /// <summary>Sets the fields that follow the error (status, ticket) of an active notification; only what changed is written and nothing new is created. False when it is not active or could not be written.</summary>
    bool TryUpdateFields(string notificationId, NotificationFields fields);

    /// <summary>The user an active notification is for; false when it is not active (archived, removed) or cannot be read.</summary>
    bool TryGetRecipient(string notificationId, out Guid recipientUserId);
}

/// <summary>What the observer needs to know about an error and where it keeps the notifications of it (the error service).</summary>
public interface INotificationStateStore
{
    bool TryGet(Guid errorId, [NotNullWhen(true)] out ErrorRecord? error);

    /// <summary>Writes the ids of the active notifications of the error (separated by ';') and the state without counting it as a change of the error.</summary>
    bool TrySetNotification(Guid errorId, string notificationIds, string state);

    /// <summary>The ids of the errors that have ended and still have active notifications (for the sweep that archives what was missed, FEATURE-2026-007 FR-B3).</summary>
    IReadOnlyList<Guid> GetEndedWithNotifications();

    /// <summary>The ids of the errors that have not ended (FEATURE-2026-010 N-03: each of them needs a notification for every manager).</summary>
    IReadOnlyList<Guid> GetActive();
}
