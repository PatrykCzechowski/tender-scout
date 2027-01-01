using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Pgvector.EntityFrameworkCore;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Persistence;

namespace TenderScout.IntegrationTests.Notices;

public sealed class NoticeRepositoryTests(PostgresFixture database)
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upsert_NewNotice_InsertsRow()
    {
        var notice = CreateNotice();

        var result = await UpsertAsync(notice);

        Assert.Equal(NoticeUpsertResult.Inserted, result);
        var row = await SingleRowAsync(notice.PublicationNumber);
        Assert.Equal(notice.Title, row.Title);
        Assert.Equal(notice.BuyerName, row.BuyerName);
        Assert.Equal(notice.MainCpvCode, row.MainCpvCode);
        Assert.Equal(notice.CpvCodes, row.CpvCodes);
        Assert.Equal(notice.PublicationDate, row.PublicationDate);
        Assert.Equal(notice.SubmissionDeadline, row.SubmissionDeadline);
        Assert.Equal(notice.Link, row.ToNotice().Link);
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(Now, row.UpdatedAt);
    }

    [Fact]
    public async Task Upsert_NoticeWithOnlyRequiredFields_RoundTrips()
    {
        var notice = new Notice(UniqueNumber(), null, null, null, [], new DateOnly(2026, 10, 20), null, null);

        await UpsertAsync(notice);

        var stored = (await SingleRowAsync(notice.PublicationNumber)).ToNotice();
        Assert.Equal(notice with { CpvCodes = stored.CpvCodes }, stored);
        Assert.Empty(stored.CpvCodes);
    }

    [Fact]
    public async Task Upsert_ChangedNotice_UpdatesFieldsAndKeepsCreatedAt()
    {
        var original = CreateNotice();
        await UpsertAsync(original);

        _time.Advance(TimeSpan.FromHours(3));
        var changed = original with
        {
            Title = "Zmieniony tytuł",
            CpvCodes = ["72000000", "72200000"],
            SubmissionDeadline = new DateOnly(2026, 12, 1),
        };
        var result = await UpsertAsync(changed);

        Assert.Equal(NoticeUpsertResult.Updated, result);
        var row = await SingleRowAsync(original.PublicationNumber);
        Assert.Equal("Zmieniony tytuł", row.Title);
        Assert.Equal(["72000000", "72200000"], row.CpvCodes);
        Assert.Equal(new DateOnly(2026, 12, 1), row.SubmissionDeadline);
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(Now.AddHours(3), row.UpdatedAt);
    }

    [Fact]
    public async Task Upsert_SameNoticeTwice_KeepsOneUnchangedRow()
    {
        var notice = CreateNotice();
        await UpsertAsync(notice);

        _time.Advance(TimeSpan.FromHours(1));
        // A fresh instance with equal content, as a later TED poll would produce.
        var result = await UpsertAsync(notice with { CpvCodes = [.. notice.CpvCodes] });

        Assert.Equal(NoticeUpsertResult.Unchanged, result);
        var row = await SingleRowAsync(notice.PublicationNumber);
        Assert.Equal(Now, row.UpdatedAt);
    }

    [Fact]
    public async Task Upsert_ProcedureIdentifierArrivesLater_KeepsTheEmbeddingAndSurvivesOlderMessages()
    {
        var original = CreateNotice();
        await UpsertAsync(original);
        var row = await SingleRowAsync(original.PublicationNumber);
        await using var context = database.CreateDbContext();
        await new NoticeEmbeddingRepository(context).SaveAsync("bge-m3", [CreateEmbedding(row.Id, original.Title!)], Ct);

        var withProcedure = original with { ProcedureId = Guid.NewGuid() };
        Assert.Equal(NoticeUpsertResult.Updated, await UpsertAsync(withProcedure));
        Assert.Equal(NoticeUpsertResult.Unchanged, await UpsertAsync(original));

        var stored = await SingleRowAsync(original.PublicationNumber);
        Assert.Equal(withProcedure.ProcedureId, stored.ToNotice().ProcedureId);
        Assert.Equal("bge-m3", stored.EmbeddingModel);
        Assert.NotNull(stored.Embedding);
    }

    [Fact]
    public async Task Upsert_DescriptionChanged_InvalidatesOnlyTheDescriptionVectorAndRejectsAnInFlightOldVector()
    {
        var original = CreateNotice() with { SearchMetadata = new NoticeSearchMetadata("Pierwotny opis", ["PL22"]) };
        await UpsertAsync(original);
        var row = await SingleRowAsync(original.PublicationNumber);
        await using var context = database.CreateDbContext();
        var repository = new NoticeEmbeddingRepository(context);
        var title = CreateEmbedding(row.Id, original.Title!);
        var oldDescription = title with { SourceDescription = row.ShortDescription };
        Assert.Equal(1, await repository.SaveAsync("bge-m3", [title], Ct));
        Assert.Equal(1, await repository.SaveAsync("bge-m3", [oldDescription], Ct, withDescription: true));

        await UpsertAsync(original with { SearchMetadata = new NoticeSearchMetadata("Nowy opis", ["PL22"]) });

        Assert.Equal(0, await repository.SaveAsync("bge-m3", [oldDescription], Ct, withDescription: true));
        var stored = await SingleRowAsync(original.PublicationNumber);
        Assert.NotNull(stored.Embedding);
        Assert.Null(stored.DescriptionEmbedding);
        Assert.Null(stored.DescriptionEmbeddingModel);
    }

    [Fact]
    public async Task SaveEmbeddings_TitleChangedAfterRead_SkipsStaleVectorAndSavesCurrentVector()
    {
        var original = CreateNotice();
        await UpsertAsync(original);
        var row = await SingleRowAsync(original.PublicationNumber);

        var changed = original with { Title = "Zmieniony tytuł" };
        await UpsertAsync(changed);

        await using var dbContext = database.CreateDbContext();
        var repository = new NoticeEmbeddingRepository(dbContext);
        var stale = CreateEmbedding(row.Id, original.Title!);
        Assert.Equal(0, await repository.SaveAsync("bge-m3", [stale], Ct));
        Assert.Null((await SingleRowAsync(original.PublicationNumber)).Embedding);

        var current = stale with { SourceText = changed.Title! };
        Assert.Equal(1, await repository.SaveAsync("bge-m3", [current], Ct));
        await UpsertAsync(changed with { BuyerName = "Inny zamawiający" });

        var stored = await SingleRowAsync(original.PublicationNumber);
        Assert.Equal("bge-m3", stored.EmbeddingModel);
        Assert.Equal(current.Vector.ToArray(), stored.Embedding!.ToArray());
    }

    [Fact]
    public async Task Upsert_TitleChanged_ClearsVectorSavedAfterImportRead()
    {
        var original = CreateNotice();
        await UpsertAsync(original);
        var row = await SingleRowAsync(original.PublicationNumber);

        await using var embeddingContext = database.CreateDbContext();
        var embeddingRepository = new NoticeEmbeddingRepository(embeddingContext);
        var interceptor = new BeforeSaveInterceptor(async cancellationToken =>
        {
            var embedding = CreateEmbedding(row.Id, original.Title!);
            Assert.Equal(1, await embeddingRepository.SaveAsync("bge-m3", [embedding], cancellationToken));
        });
        var options = new DbContextOptionsBuilder<TenderScoutDbContext>()
            .UseNpgsql(database.ConnectionString, npgsql => npgsql.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var importContext = new TenderScoutDbContext(options);

        var changed = original with { Title = "Zmieniony tytuł" };
        Assert.Equal(NoticeUpsertResult.Updated, await new NoticeRepository(importContext, _time).UpsertAsync(changed, Ct));

        var stored = await SingleRowAsync(original.PublicationNumber);
        Assert.Equal(changed.Title, stored.Title);
        Assert.Null(stored.Embedding);
        Assert.Null(stored.EmbeddingModel);
    }

    [Fact]
    public async Task NoticesTable_RejectsDuplicatePublicationNumber()
    {
        var number = UniqueNumber();
        await using var dbContext = database.CreateDbContext();
        dbContext.Notices.Add(NoticeEntity.Create(CreateNotice(number), Now));
        dbContext.Notices.Add(NoticeEntity.Create(CreateNotice(number), Now));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync(Ct));

        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        Assert.Equal("ux_notices_publication_number", postgres.ConstraintName);
    }

    [Fact]
    public async Task Migrations_CoverTheCurrentModel()
    {
        await using var dbContext = database.CreateDbContext();

        Assert.False(dbContext.Database.HasPendingModelChanges(), "The model has changes without a migration; run `dotnet ef migrations add`.");
        Assert.Empty(await dbContext.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task DescriptionRankingMigration_PreservesAnExistingNotice()
    {
        var connection = await database.CreateIsolatedDatabaseAsync("20270101171600_AddNoticeProcedureId");
        await using var context = database.CreateDbContext(connection);
        var day = DateOnly.FromDateTime(Now.UtcDateTime);
        var number = UniqueNumber();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notices (publication_number, title, cpv_codes, publication_date, created_at, updated_at)
            VALUES ({number}, {"Wcześniejszy tytuł"}, ARRAY[]::text[], {day}, {Now}, {Now})
            """, Ct);

        await context.Database.MigrateAsync(Ct);

        var row = await context.Notices.AsNoTracking().SingleAsync(n => n.PublicationNumber == number, Ct);
        Assert.Equal("Wcześniejszy tytuł", row.Title);
        Assert.Empty(row.PerformanceRegions);
        Assert.Null(row.DescriptionEmbedding);
    }

    /// <summary>Each upsert runs in its own context, like separate worker runs would.</summary>
    private async Task<NoticeUpsertResult> UpsertAsync(Notice notice)
    {
        await using var dbContext = database.CreateDbContext();
        return await new NoticeRepository(dbContext, _time).UpsertAsync(notice, Ct);
    }

    private async Task<NoticeEntity> SingleRowAsync(string publicationNumber)
    {
        await using var dbContext = database.CreateDbContext();
        return await dbContext.Notices.AsNoTracking().SingleAsync(n => n.PublicationNumber == publicationNumber, Ct);
    }

    /// <summary>Tests share one database, so each uses its own publication numbers.</summary>
    private static string UniqueNumber() => $"{Random.Shared.Next(100_000, 999_999)}-{Guid.NewGuid():N}"[..32];

    private static NoticeEmbedding CreateEmbedding(long noticeId, string title)
    {
        var vector = new float[NoticeEmbedding.Dimensions];
        vector[0] = 1;
        return new NoticeEmbedding(noticeId, title, vector);
    }

    private sealed class BeforeSaveInterceptor(Func<CancellationToken, Task> beforeSave) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await beforeSave(cancellationToken);
            return result;
        }
    }

    private static Notice CreateNotice(string? publicationNumber = null) =>
        new(
            PublicationNumber: publicationNumber ?? UniqueNumber(),
            Title: "Polska – Usługi informatyczne – Utrzymanie systemu SIOEZ",
            BuyerName: "Centralna Komisja Egzaminacyjna",
            MainCpvCode: "72000000",
            CpvCodes: ["72000000", "72100000"],
            PublicationDate: new DateOnly(2026, 10, 20),
            SubmissionDeadline: new DateOnly(2026, 11, 3),
            Link: new Uri("https://ted.europa.eu/pl/notice/-/detail/722762-2026"));
}
