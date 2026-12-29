using FSDEV.Common.Logger;
using FSDEV.FES.Server.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.MOD.Emt.Emt.Chat;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using EmtModuleConfig = FSDEV.MOD.Emt.Emt.ModuleConfig.ModuleConfig;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>
/// Starts the chat about errors. It is called once at the end of the EMT start and is isolated from it: Chat.Enabled false → nothing is
/// registered; a failing start is logged and the requests are answered with Unavailable, while the rest of EMT keeps running.
/// </summary>
public sealed class ChatModule
{
    private const string LOG_PREFIX = $"[{nameof(ChatModule)}]";
    private const string ILP_ROOT = $"{Constants.Ilp.Paths.ROOT}/Chat";
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromMinutes(5);

    /// <summary>Always set; without <see cref="Chat"/> it answers every request with Unavailable.</summary>
    public ChatMessageHandler Handler { get; }
    public ChatService? Chat { get; }
    public ChatPushService? Push { get; }
    public ChatRetention? Retention { get; }

    private ChatModule(ChatMessageHandler handler, ChatService? chat = null, ChatPushService? push = null, ChatRetention? retention = null)
    {
        Handler = handler;
        Chat = chat;
        Push = push;
        Retention = retention;
    }

    /// <summary>Never throws and never fails the EMT start; null = the chat is disabled or its handler could not be registered.</summary>
    /// <param name="index">All errors, already loaded.</param>
    public static ChatModule? TryStart(IClientController ilp, Client<EmtSession, EmtWebsocket> fsClient, EmtPermissionService permissions, EmtModuleConfig config, ErrorIndex index, ErrorService errors, IClock clock, CancellationToken stoppingToken)
    {
        try
        {
            if (!ChatConfig.IsEnabled(config.JsonRepresentation))
            {
                Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Chat.Enabled is not true, the chat is not started");
                return null;
            }

            var queue = new BackgroundQueue(stoppingToken);
            var access = new EmtChatAccess(permissions);
            var module = Build(new IlpChatStore(ilp, ILP_ROOT), access, new FesPushSender(fsClient), index, errors, clock, queue);

            if (!fsClient.TryAddMessageHandler(ChatConstants.MESSAGE_HANDLER_ID, module.Handler.HandleMessage))
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Could not add the chat message handler");
                return null;
            }

            if (module.Chat is not null)
            {
                queue.Start();
                if (config.NotificationsEnabled)
                {
                    StartNotifications(ilp, config.NotificationsFacilityId, module, access, queue, stoppingToken);
                }
            }

            Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Chat started ({(module.Chat is null ? "unavailable" : $"{module.Chat.Count} conversations")})");
            return module;
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} The chat could not be started");
            return null;
        }
    }

    /// <summary>Creates the parts without registering anything at FES (used by <see cref="TryStart"/> and the tests); the handler is in unavailable mode if a step failed.</summary>
    internal static ChatModule Build(IChatStore store, IChatAccess access, IPushSender sender, ErrorIndex index, ErrorService errors, IClock clock, BackgroundQueue queue)
    {
        try
        {
            var chat = new ChatService(store, new ErrorChatTopicSource(index, clock), access, clock);
            var quickMessages = new QuickMessageService(store, access);
            if (store.TryEnsureRoots() && chat.TryLoad() && quickMessages.TryLoad())
            {
                var push = new ChatPushService(sender, access);
                chat.AddObserver(push);
                quickMessages.Changed = push.SendQuickMessagesChanged;
                errors.AddObserver(new ErrorChatObserver(chat, queue));
                return new ChatModule(new ChatMessageHandler(chat, quickMessages), chat, push, new ChatRetention(chat));
            }
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Error while starting the chat");
        }

        Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The chat is unavailable, every request is answered with Unavailable");
        return new ChatModule(new ChatMessageHandler());
    }

    /// <summary>Deletes the conversations of ended errors now and then again and again.</summary>
    public async Task RunRetentionAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        while (Retention is not null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                _ = Retention.RunOnce();
            }
            catch (Exception exception)
            {
                Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} Deleting the conversations of ended errors failed");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static void StartNotifications(IClientController ilp, Guid facilityId, ChatModule module, IChatAccess access, BackgroundQueue queue, CancellationToken stoppingToken)
    {
        var publisher = new ChatNotificationPublisher(ilp, Constants.Service.APP_NAME, facilityId, queue) { OpenRequested = module.Push!.SendOpenChat };
        var observer = new ChatNotificationObserver(module.Chat!, access, publisher, queue);
        module.Chat!.AddObserver(observer);

        // the button of older notifications must work right after the start and again after the client was dropped; a missing module is asked less and less often
        _ = Task.Run(async () =>
        {
            var wait = FirstRetry;
            while (!stoppingToken.IsCancellationRequested)
            {
                wait = publisher.TryRegisterExistingType() ? FirstRetry : TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, SlowestRetry.Ticks));
                observer.RetryLeftOver();
                try
                {
                    await Task.Delay(wait, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, CancellationToken.None);
    }
}
