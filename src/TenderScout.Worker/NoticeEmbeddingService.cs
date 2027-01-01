using Microsoft.Extensions.Options;
using TenderScout.Infrastructure.Embeddings;

namespace TenderScout.Worker;

/// <summary>Processes pending notice titles at startup and on subsequent ticks.</summary>
public sealed partial class NoticeEmbeddingService(
    IServiceScopeFactory scopeFactory,
    IOptions<NoticeEmbeddingScheduleOptions> options,
    TimeProvider timeProvider,
    ILogger<NoticeEmbeddingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            LogDisabled(logger);
            return;
        }

        LogStarted(logger, settings.Interval);
        using var timer = new PeriodicTimer(settings.Interval, timeProvider);
        do
        {
            await EmbedOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task EmbedOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var embedder = scope.ServiceProvider.GetRequiredService<NoticeEmbedder>();
            await embedder.RunAsync(stoppingToken);
            await embedder.RunAsync(stoppingToken, withDescription: true);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            LogRunFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Generating notice title embeddings every {Interval}")]
    private static partial void LogStarted(ILogger logger, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notice title embedding is switched off (NoticeEmbedding:Enabled is false)")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Notice title embedding run failed; retrying on the next tick")]
    private static partial void LogRunFailed(ILogger logger, Exception exception);
}
