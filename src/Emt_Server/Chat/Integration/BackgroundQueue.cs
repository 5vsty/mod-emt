using FSDEV.Common.Logger;
using System.Threading.Channels;

namespace FSDEV.MOD.Emt.Emt_Server.Chat.Integration;

/// <summary>
/// Runs jobs one after the other away from the caller. Changes of errors and clicks on notifications can arrive on the thread of the ILP client,
/// and a change request sent from there would wait for that thread for ever. A failing job is logged, the next one runs.
/// </summary>
public class BackgroundQueue
{
    private const string LOG_PREFIX = $"[{nameof(BackgroundQueue)}]";

    private readonly Channel<Action> Jobs = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationToken StoppingToken;

    public BackgroundQueue(CancellationToken stoppingToken)
    {
        StoppingToken = stoppingToken;
    }

    public void Start() => _ = Task.Run(RunAsync, CancellationToken.None);

    public virtual void Enqueue(Action job) => _ = Jobs.Writer.TryWrite(job);

    public virtual void EnqueueAfter(TimeSpan delay, Action job) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(delay, StoppingToken);
            Enqueue(job);
        }
        catch (OperationCanceledException)
        {
            // the module is stopping
        }
    }, CancellationToken.None);

    protected static void Run(Action job)
    {
        try
        {
            job();
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, exception, $"{LOG_PREFIX} A job of the chat failed");
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var job in Jobs.Reader.ReadAllAsync(StoppingToken))
            {
                Run(job);
            }
        }
        catch (OperationCanceledException)
        {
            // the module is stopping
        }
    }
}
