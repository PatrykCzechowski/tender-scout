extern alias WorkerHost;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Embeddings;
using TenderScout.Infrastructure.Persistence;
using TenderScout.Tests.Shared;
using WorkerHost::TenderScout.Worker;

namespace TenderScout.IntegrationTests.Embeddings;

public sealed class NoticeEmbedderTests(PostgresFixture database)
{
    private const string Model = "bge-m3";

    private readonly FakeEmbeddingGenerator _generator = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Run_DescriptionVariantEmbedsTitleAndDescriptionTogether()
    {
        var connection = await SeedAsync("Dostawa autobusów", "Remont drogi");
        await using (var context = database.CreateDbContext(connection))
        {
            await context.Notices.Where(row => row.Title == "Dostawa autobusów")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ShortDescription, "Autobusy elektryczne"), Ct);
        }

        Assert.Equal(new NoticeEmbeddingReport(1, 0, 1), await RunAsync(connection, withDescription: true));
        Assert.Equal(["Dostawa autobusów\nAutobusy elektryczne"], Assert.Single(_generator.Calls));
        var stored = await ReadNoticesAsync(connection);
        Assert.Equal(Model, stored[0].DescriptionEmbeddingModel);
        Assert.Null(stored[0].Embedding);
        Assert.Null(stored[1].DescriptionEmbedding);
    }

    [Fact]
    public async Task Run_UsesConfiguredBatchesAndModel_SkipsBlankTitlesAndCurrentVectors()
    {
        var connection = await SeedAsync("Dostawa autobusów", null, " \t", "Remont drogi", "Zakup sprzętu");
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddChunkEmbeddings();
        builder.Services.AddScoped(_ => database.CreateDbContext(connection));
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_generator);
        builder.Services.Configure<EmbeddingOptions>(options =>
        {
            options.Endpoint = "http://localhost:11434";
            options.Model = Model;
            options.BatchSize = 2;
        });
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        var embedder = scope.ServiceProvider.GetRequiredService<NoticeEmbedder>();

        Assert.Equal(new NoticeEmbeddingReport(3, 0, 2), await embedder.RunAsync(Ct));
        Assert.Equal(["Dostawa autobusów", "Remont drogi"], _generator.Calls[0]);
        Assert.Equal(["Zakup sprzętu"], _generator.Calls[1]);
        Assert.Equal(new NoticeEmbeddingReport(0, 0, 0), await embedder.RunAsync(Ct));
        Assert.Equal(2, _generator.Calls.Count);

        var rows = await ReadNoticesAsync(connection);
        Assert.All(rows.Where(row => string.IsNullOrWhiteSpace(row.Title)), row => Assert.Null(row.Embedding));
        Assert.All(rows.Where(row => !string.IsNullOrWhiteSpace(row.Title)), row =>
        {
            Assert.Equal(Model, row.EmbeddingModel);
            Assert.Equal(FakeEmbeddingGenerator.VectorFor(row.Title!), row.Embedding!.ToArray());
        });

        Assert.Equal(new NoticeEmbeddingReport(3, 0, 2), await RunAsync(connection, "new-model"));
        Assert.All((await ReadNoticesAsync(connection)).Where(row => row.Embedding is not null),
            row => Assert.Equal("new-model", row.EmbeddingModel));
    }

    [Fact]
    public async Task Run_TitleChangedDuringGeneration_DefersItAndContinuesWithNextNotice()
    {
        var connection = await SeedAsync("Dostawa autobusów", "Remont drogi");
        var original = (await ReadNoticesAsync(connection))[0];
        using var importContext = database.CreateDbContext(connection);
        _generator.Transform = vectors =>
        {
            if (_generator.Calls.Count == 1)
            {
                importContext.Notices.Where(row => row.Id == original.Id)
                    .ExecuteUpdate(update => update.SetProperty(row => row.Title, "Dostawa autobusów elektrycznych"));
            }

            return vectors;
        };

        Assert.Equal(new NoticeEmbeddingReport(1, 1, 2), await RunAsync(connection, batchSize: 1));
        Assert.Null((await ReadNoticesAsync(connection))[0].Embedding);
        Assert.Equal(["Dostawa autobusów", "Remont drogi"], _generator.Calls.SelectMany(call => call));

        Assert.Equal(new NoticeEmbeddingReport(1, 0, 1), await RunAsync(connection, batchSize: 1));
        Assert.Equal(["Dostawa autobusów elektrycznych"], _generator.Calls[^1]);
    }

    [Theory]
    [InlineData(true, "expected 2 vectors, got 1")]
    [InlineData(false, "expected 1024 dimensions, got 3")]
    public async Task Run_InvalidSecondBatch_KeepsSavedProgressAndResumesFromPendingRows(bool wrongCount, string message)
    {
        var connection = await SeedAsync("Pierwszy", "Drugi", "Trzeci", "Czwarty");
        _generator.Transform = vectors =>
        {
            if (_generator.Calls.Count != 2)
            {
                return vectors;
            }

            return wrongCount ? [vectors[0]] : [vectors[0], new float[3]];
        };

        var error = await Assert.ThrowsAsync<NoticeEmbeddingException>(() => RunAsync(connection));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        var rows = await ReadNoticesAsync(connection);
        Assert.All(rows.Take(2), row => Assert.Equal(Model, row.EmbeddingModel));
        Assert.All(rows.Skip(2), row => Assert.Null(row.Embedding));

        Assert.Equal(new NoticeEmbeddingReport(2, 0, 1), await RunAsync(connection));
        Assert.Equal(["Trzeci", "Czwarty"], _generator.Calls[^1]);
    }

    [Fact]
    public async Task Worker_Enabled_RetriesAfterStartupFailureAndProcessesPendingTitles()
    {
        var connection = await SeedAsync("Dostawa autobusów");
        var clock = new FakeTimeProvider();
        var settings = Options.Create(new NoticeEmbeddingScheduleOptions());
        var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var provider = new ServiceCollection()
            .AddScoped(_ => database.CreateDbContext(connection))
            .AddScoped(services =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstAttempt.SetResult();
                    throw new InvalidOperationException("Temporary startup failure");
                }

                var context = services.GetRequiredService<TenderScoutDbContext>();
                return new NoticeEmbedder(_generator, new NoticeEmbeddingRepository(context),
                    Options.Create(new EmbeddingOptions { Model = Model }), NullLogger<NoticeEmbedder>.Instance);
            })
            .BuildServiceProvider();
        using var service = new NoticeEmbeddingService(
            provider.GetRequiredService<IServiceScopeFactory>(), settings, clock, NullLogger<NoticeEmbeddingService>.Instance);

        await service.StartAsync(Ct);
        try
        {
            await firstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Null((await ReadNoticesAsync(connection))[0].Embedding);
            clock.Advance(settings.Value.Interval);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while ((await ReadNoticesAsync(connection))[0].EmbeddingModel != Model)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }

            Assert.Equal(2, Volatile.Read(ref attempts));
        }
        finally
        {
            await service.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task Worker_Disabled_CompletesWithoutResolvingAnEmbedder()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var service = new NoticeEmbeddingService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new NoticeEmbeddingScheduleOptions { Enabled = false }),
            new FakeTimeProvider(),
            NullLogger<NoticeEmbeddingService>.Instance);

        await service.StartAsync(Ct);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    private async Task<string> SeedAsync(params string?[] titles)
    {
        var connection = await database.CreateIsolatedDatabaseAsync();
        await using var dbContext = database.CreateDbContext(connection);
        dbContext.Notices.AddRange(titles.Select((title, index) => NoticeEntity.Create(
            new Notice($"{index + 1}-2026", title, null, null, [], new DateOnly(2026, 12, 1), null, null),
            DateTimeOffset.UnixEpoch)));
        await dbContext.SaveChangesAsync(Ct);
        return connection;
    }

    private async Task<List<NoticeEntity>> ReadNoticesAsync(string connection)
    {
        await using var dbContext = database.CreateDbContext(connection);
        return await dbContext.Notices.AsNoTracking().OrderBy(row => row.Id).ToListAsync(Ct);
    }

    private async Task<NoticeEmbeddingReport> RunAsync(string connection, string model = Model, int batchSize = 2, bool withDescription = false)
    {
        await using var dbContext = database.CreateDbContext(connection);
        var options = Options.Create(new EmbeddingOptions { Model = model, BatchSize = batchSize });
        var embedder = new NoticeEmbedder(_generator, new NoticeEmbeddingRepository(dbContext),
            options, NullLogger<NoticeEmbedder>.Instance);
        return await embedder.RunAsync(Ct, withDescription);
    }
}
