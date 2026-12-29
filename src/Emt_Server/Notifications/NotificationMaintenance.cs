using FSDEV.Common.Logger;

namespace FSDEV.MOD.Emt.Emt_Server.Notifications;

/// <summary>
/// One pass of the background task of the notifications, run every 10 s: the stored buttons written in an earlier pass are checked (D-01), the existing types are
/// registered again until it works (after the start and after the client was dropped), and the notifications of ended errors are archived every 5 minutes.
/// FEATURE-2026-007 CR-01: each step catches its own exceptions, so a failure of ILP or of the Notifications module in one step neither stops the others nor ends
/// the background task (which is the only way the Open button works again after a reset, and the only sweep of missed archives).
/// </summary>
internal sealed class NotificationMaintenance
{
    private const string LOG_PREFIX = $"[{nameof(NotificationMaintenance)}]";

    /// <summary>The registration is tried every pass (10 s) for the first hour, then every 5 minutes.</summary>
    internal const int FAST_REGISTRATION_ATTEMPTS = 360;
    internal static readonly TimeSpan SlowRegistrationInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly IlpNotificationPublisher Publisher;
    private readonly Action Sweep;
    private int Attempts;
    private DateTime LastAttempt = DateTime.MinValue;
    private DateTime LastSweep = DateTime.MinValue;

    public NotificationMaintenance(IlpNotificationPublisher publisher, Action sweep)
    {
        Publisher = publisher;
        Sweep = sweep;
    }

    /// <summary>Runs one pass; never throws.</summary>
    public void RunOnce(DateTime now)
    {
        // the stored buttons written in an earlier pass are read again here, one pass later, and written again when they are still not Open only (D-01)
        Try("The check of the stored buttons", () =>
        {
            if (Publisher.HasButtonsToCheck)
            {
                Publisher.CheckStoredButtons();
            }
        });

        // without the client of the Notifications module no button of a notification does anything; the registration is done again whenever the client was dropped
        if (!Publisher.ExistingTypesRegistered && (Attempts < FAST_REGISTRATION_ATTEMPTS || now - LastAttempt >= SlowRegistrationInterval))
        {
            Attempts++;
            LastAttempt = now;
            Try("The registration of the existing notification types", () =>
            {
                if (Publisher.TryRegisterExistingTypes())
                {
                    Attempts = 0;
                }
            });
        }

        // the sweep gets its client on its own: it runs at the start and every 5 minutes, also while the module is missing
        if (now - LastSweep >= SweepInterval)
        {
            LastSweep = now;
            Try("The sweep of the notifications of ended errors", Sweep);
        }
    }

    private static void Try(string step, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} {step} failed, tried again in the next pass");
        }
    }
}
