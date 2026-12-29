using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using System.Diagnostics.CodeAnalysis;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>The topics of the chat are the errors: the reporter owns the topic, it is open as long as the error is active (also with a ticket).</summary>
public sealed class ErrorChatTopicSource : IChatTopicSource
{
    public const string TOPIC_TYPE = "EmtError";

    private readonly ErrorIndex Index;
    private readonly IClock Clock;

    public ErrorChatTopicSource(ErrorIndex index, IClock clock)
    {
        Index = index;
        Clock = clock;
    }

    public bool TryGet(Guid topicId, [NotNullWhen(true)] out ChatTopic? topic)
    {
        topic = Index.TryGet(topicId, out var error) ? ToTopic(error) : null;
        return topic is not null;
    }

    public IReadOnlyList<ChatTopic> GetOpenByOwner(Guid userId) =>
        Index.GetOfReporter(userId, Clock.UtcNowMs, 0, Constants.Limits.MAX_MY_ERRORS).Where(error => ErrorLifecycle.IsActive(error.Status)).Select(ToTopic).ToList();

    /// <summary>The error code is left out on purpose: the reporter's pages never show it.</summary>
    private static ChatTopic ToTopic(ErrorRecord error)
    {
        var workstation = error.GetWorkstationText();
        return new ChatTopic(error.Id, TOPIC_TYPE, error.CodeTitle, error.ErrorNumber, workstation.Length > 0 ? workstation : error.LocationPath, error.ReporterUserId, error.ReporterName, error.ReportedAt, ErrorLifecycle.IsActive(error.Status));
    }
}
