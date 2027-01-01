using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using TenderScout.Domain.Documents;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Persistence;
using TenderScout.Infrastructure.Tools;
using TenderScout.IntegrationTests.Tools;
using TenderScout.IntegrationTests.Security;

namespace TenderScout.IntegrationTests.Notices;

/// <summary><c>GET /notices</c> through HTTP on the API in memory, with invented notices and documents.</summary>
public sealed class NoticesEndpointTests(PostgresFixture database)
{
    private static readonly DateOnly Published = new(2026, 11, 2);
    private static readonly DateOnly Deadline = new(2026, 12, 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Notice_HasItsNineFields_AndMissingValuesAreNull()
    {
        var full = new Notice(
            "123456-2026", "Dostawa serwerów", "Urząd Alfa", "72000000", ["72000000", "48820000"],
            Published, Deadline, new Uri("https://ted.europa.eu/pl/notice/-/detail/123456-2026"));
        var connection = await SeedAsync([full, Notice("100001-2026", title: null)], ["123456-2026"]);

        var notices = (await GetAsync(connection, "")).GetProperty("notices");

        var first = notices[0];
        Assert.Equal(
            ["publicationNumber", "title", "buyerName", "mainCpvCode", "cpvCodes", "publicationDate", "submissionDeadline", "link", "hasDocuments"],
            first.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["72000000", "48820000"], first.GetProperty("cpvCodes").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("2026-12-10", first.GetProperty("submissionDeadline").GetString());
        Assert.Equal("https://ted.europa.eu/pl/notice/-/detail/123456-2026", first.GetProperty("link").GetString());
        Assert.True(first.GetProperty("hasDocuments").GetBoolean());

        var empty = notices[1];
        Assert.All(
            new[] { "title", "buyerName", "mainCpvCode", "submissionDeadline", "link" },
            field => Assert.Equal(JsonValueKind.Null, empty.GetProperty(field).ValueKind));
        Assert.Equal(0, empty.GetProperty("cpvCodes").GetArrayLength());
        Assert.False(empty.GetProperty("hasDocuments").GetBoolean());
    }

    [Fact]
    public async Task Filters_FindTheSameNoticesAsTheSearchTool()
    {
        var connection = await SeedAsync(
            [
                Notice("100001-2026", "Dostawa serwerów", "Urząd Alfa", "72000000", deadline: Deadline),
                Notice("100002-2026", "Usługi sprzątania", "Zakład serwerów", "90900000", ["90900000", "72250000"], Deadline.AddDays(1)),
                Notice("100003-2026", "Dostawa mebli", "Gmina Beta", "39100000", deadline: Deadline.AddDays(-1)),
                Notice("100004-2026", "Oprogramowanie biurowe", "Gmina Beta", "48000000", deadline: Deadline.AddDays(30)),
                Notice("100005-2026", "Serwis serwerów", "Urząd Alfa", "72000000"),
            ],
            []);
        object[] filters =
        [
            new { query = "serwer" },
            new { query = " Dostawa  Alfa " },
            new { cpvPrefix = "72" },
            new { cpvPrefix = " 72250000 " },
            new { deadlineFrom = "2026-12-10" },
            new { deadlineTo = " 2026-12-10 " },
            new { deadlineFrom = "2026-12-10", deadlineTo = "2026-12-11" },
            new { query = "serwer", cpvPrefix = "72", deadlineFrom = "2026-12-01", deadlineTo = "2026-12-31" },
        ];
        await using var mcp = await McpTestHost.StartAsync(connection);

        foreach (var filter in filters)
        {
            var fromTool = (await mcp.CallAsync<NoticeSearchResult>("search_notices", filter)).Notices.Select(n => n.PublicationNumber);
            var fromEndpoint = Numbers(await GetAsync(connection, QueryString(filter)));
            Assert.Equal(fromTool.Order(), fromEndpoint.Order());
        }
    }

    [Fact]
    public async Task Total_CountsEveryMatch_WhateverTheLimit()
    {
        var connection = await SeedAsync([.. Enumerable.Range(1, 60).Select(i => Notice($"{100000 + i}-2026", deadline: Deadline))], []);

        var byDefault = await GetAsync(connection, "");
        var one = await GetAsync(connection, "?limit=1");
        var all = await GetAsync(connection, "?limit=200");

        Assert.Equal((60, 50), (byDefault.GetProperty("total").GetInt32(), byDefault.GetProperty("notices").GetArrayLength()));
        Assert.Equal((60, 1), (one.GetProperty("total").GetInt32(), one.GetProperty("notices").GetArrayLength()));
        Assert.Equal(60, all.GetProperty("notices").GetArrayLength());
        Assert.Equal((0, 0), await CountsAsync(connection, "?query=nieistniejące"));
    }

    [Fact]
    public async Task Order_IsSoonestDeadlineFirst_ThenPublicationNumber_WithoutADeadlineLast()
    {
        var connection = await SeedAsync(
            [
                Notice("100001-2026"),
                Notice("100002-2026", deadline: Deadline.AddDays(5), published: Published.AddDays(9)),
                Notice("100004-2026", deadline: Deadline),
                Notice("100003-2026", deadline: Deadline),
                Notice("100005-2026", deadline: Deadline.AddDays(-3), published: Published.AddDays(-9)),
            ],
            []);

        Assert.Equal(
            ["100005-2026", "100003-2026", "100004-2026", "100002-2026", "100001-2026"],
            Numbers(await GetAsync(connection, "")));
    }

    [Fact]
    public async Task HasDocuments_FlagsAndFiltersNotices_AndOnlyReads()
    {
        var connection = await SeedAsync(
            [Notice("100001-2026", deadline: Deadline), Notice("100002-2026", deadline: Deadline)],
            ["100001-2026", "100001-2026", "999999-2026"]);

        var all = await GetAsync(connection, "");
        Assert.Equal([true, false], all.GetProperty("notices").EnumerateArray().Select(n => n.GetProperty("hasDocuments").GetBoolean()));
        Assert.Equal(["100001-2026"], Numbers(await GetAsync(connection, "?hasDocuments=true")));
        Assert.Equal(["100001-2026"], Numbers(await GetAsync(connection, "?hasDocuments=TRUE")));
        Assert.Equal(["100002-2026"], Numbers(await GetAsync(connection, "?hasDocuments=False")));

        await using var dbContext = database.CreateDbContext(connection);
        Assert.Equal(2, await dbContext.Notices.CountAsync(Ct));
        Assert.Equal(3, await dbContext.Documents.CountAsync(Ct));
        Assert.All(await dbContext.Notices.ToListAsync(Ct), n => Assert.Equal(DateTimeOffset.UnixEpoch, n.UpdatedAt));
    }

    [Theory]
    [InlineData("?query=", "query")]
    [InlineData("?query=%20%20%20", "query")]
    [InlineData("?cpvPrefix=7", "cpvPrefix")]
    [InlineData("?cpvPrefix=72a", "cpvPrefix")]
    [InlineData("?deadlineFrom=2026-02-30", "deadlineFrom")]
    [InlineData("?deadlineTo=10.12.2026", "deadlineTo")]
    [InlineData("?deadlineFrom=2026-12-10&deadlineTo=2026-12-09", "deadlineTo")]
    [InlineData("?hasDocuments=maybe", "hasDocuments")]
    [InlineData("?hasDocuments=", "hasDocuments")]
    [InlineData("?limit=0", "limit")]
    [InlineData("?limit=201", "limit")]
    [InlineData("?limit=abc", "limit")]
    [InlineData("?limit=", "limit")]
    public async Task InvalidParameter_Is400ProblemDetailsNamingIt_InEveryEnvironment_WithoutQuerying(string queryString, string parameter)
    {
        foreach (var environment in new[] { "Development", "Production" })
        {
            var problem = await GetProblemAsync(queryString, environment);

            Assert.Equal([parameter], problem.GetProperty("errors").EnumerateObject().Select(e => e.Name));
        }
    }

    [Fact]
    public async Task SeveralInvalidParameters_AreReportedTogether()
    {
        var problem = await GetProblemAsync($"?query={new string('a', 201)}&cpvPrefix=7&limit=abc&hasDocuments=yes", "Production");

        Assert.Equal(
            ["cpvPrefix", "hasDocuments", "limit", "query"],
            problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Order());
    }

    [Fact]
    public async Task Similar_RanksByCosineAndAppliesLimit_UsingOnlyStoredVectorsFromTheConfiguredModel()
    {
        var notices = Enumerable.Range(1, 8).Select(i => Notice($"{100000 + i}-2026", $"Ogłoszenie {i}")).ToArray();
        var connection = await SeedAsync(notices, []);
        await using (var context = database.CreateDbContext(connection))
        {
            var rows = await context.Notices.OrderBy(row => row.PublicationNumber).ToListAsync(Ct);
            var repository = new NoticeEmbeddingRepository(context);
            Assert.Equal(6, await repository.SaveAsync("bge-m3", [
                Embedding(rows[0], 1, 0),
                Embedding(rows[1], 0, 1),
                Embedding(rows[2], 2, 0),
                Embedding(rows[3], 1, 1),
                Embedding(rows[4], -1, 0),
                Embedding(rows[5], 0, 0),
            ], Ct));
            Assert.Equal(1, await repository.SaveAsync("another-model", [Embedding(rows[6], 1, 0)], Ct));
        }

        await using var api = CreateApi(connection);
        using var client = api.CreateClient().WithToken();
        var all = await client.GetFromJsonAsync<SimilarNotice[]>("/notices/100001-2026/similar", Ct);
        Assert.NotNull(all);
        Assert.Equal(["100003-2026", "100004-2026", "100002-2026", "100005-2026"], all.Select(row => row.PublicationNumber));
        Assert.Equal(1, all[0].Similarity, precision: 6);
        Assert.Equal(Math.Sqrt(0.5), all[1].Similarity, precision: 6);
        Assert.Equal(0, all[2].Similarity, precision: 6);
        Assert.Equal(-1, all[3].Similarity, precision: 6);
        Assert.Equal("Ogłoszenie 3", all[0].Title);

        var limited = await client.GetFromJsonAsync<SimilarNotice[]>("/notices/100001-2026/similar?limit=1", Ct);
        Assert.Equivalent(all[0], Assert.Single(limited!), strict: true);
    }

    [Fact]
    public async Task Similar_DistinguishesMissingSourceUnusableEmbeddingAndNoMatches()
    {
        var connection = await SeedAsync(
            [Notice("100001-2026"), Notice("100002-2026"), Notice("100003-2026"), Notice("100004-2026")], []);
        await using (var context = database.CreateDbContext(connection))
        {
            var rows = await context.Notices.OrderBy(row => row.PublicationNumber).ToListAsync(Ct);
            var repository = new NoticeEmbeddingRepository(context);
            await repository.SaveAsync("another-model", [Embedding(rows[1], 1, 0)], Ct);
            await repository.SaveAsync("bge-m3", [Embedding(rows[2], 0, 0), Embedding(rows[3], 1, 0)], Ct);
        }

        await using var api = CreateApi(connection);
        using var client = api.CreateClient().WithToken();
        foreach (var number in new[] { "100001-2026", "100002-2026", "100003-2026" })
        {
            using var unavailable = await client.GetAsync($"/notices/{number}/similar", Ct);
            Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        }

        using var missing = await client.GetAsync("/notices/999999-2026/similar", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<SimilarNotice[]>("/notices/100004-2026/similar", Ct))!);
    }

    [Fact]
    public async Task Similar_SkipsSourceProcedureAndKeepsOneResultPerKnownProcedure_BeforeApplyingLimit()
    {
        var sourceProcedure = Guid.NewGuid();
        var otherProcedure = Guid.NewGuid();
        var notices = new[]
        {
            Notice("100001-2026") with { ProcedureId = sourceProcedure },
            Notice("100002-2026", "Korekta") with { ProcedureId = sourceProcedure },
            Notice("100003-2026") with { ProcedureId = otherProcedure },
            Notice("100004-2026") with { ProcedureId = otherProcedure },
            Notice("100005-2026") with { ProcedureId = Guid.NewGuid() },
            Notice("100006-2026"),
            Notice("100007-2026"),
        };
        var connection = await SeedAsync(notices, []);
        await using (var context = database.CreateDbContext(connection))
        {
            var rows = await context.Notices.OrderBy(row => row.PublicationNumber).ToListAsync(Ct);
            Assert.Equal(7, await new NoticeEmbeddingRepository(context).SaveAsync("bge-m3", [
                Embedding(rows[0], 1, 0), Embedding(rows[1], 1, 0), Embedding(rows[2], 1, 1),
                Embedding(rows[3], 1, 0), Embedding(rows[4], 1, 0.1f), Embedding(rows[5], 1, 0.2f),
                Embedding(rows[6], 1, 0.2f),
            ], Ct));
        }

        await using var api = CreateApi(connection);
        using var client = api.CreateClient().WithToken();
        var matches = await client.GetFromJsonAsync<SimilarNotice[]>("/notices/100001-2026/similar?limit=4", Ct);

        Assert.Equal(["100004-2026", "100005-2026", "100006-2026", "100007-2026"], matches!.Select(match => match.PublicationNumber));
    }

    [Fact]
    public async Task Similar_DescriptionVariantFiltersBeforeRankingAndGrouping()
    {
        var procedure = Guid.NewGuid();
        var published = new DateOnly(2026, 12, 1);
        var openUntil = new DateOnly(2027, 1, 15);
        var source = Notice("100001-2026", deadline: openUntil, published: published) with
        {
            SearchMetadata = new NoticeSearchMetadata("Opis źródła", ["PL91"]),
        };
        var valid = source with
        {
            PublicationNumber = "100002-2026",
            ProcedureId = procedure,
            SearchMetadata = new NoticeSearchMetadata("Opis wykonania na Śląsku", ["PL2", "PL22", "PL22A"]),
        };
        var connection = await SeedAsync([
            source, valid,
            valid with { PublicationNumber = "100003-2026", SearchMetadata = source.SearchMetadata },
            valid with { PublicationNumber = "100004-2026", ProcedureId = null, SubmissionDeadline = null },
            valid with { PublicationNumber = "100005-2026", ProcedureId = null, PublicationDate = published.AddDays(-1) },
            valid with { PublicationNumber = "100006-2026", ProcedureId = null, SubmissionDeadline = openUntil.AddDays(-10) },
        ], []);
        await using (var context = database.CreateDbContext(connection))
        {
            var stored = await context.Notices.OrderBy(row => row.PublicationNumber).ToListAsync(Ct);
            var vectors = stored.Select((row, i) =>
                Embedding(row, 1, i == 1 ? 1 : 0) with { SourceDescription = row.ShortDescription }).ToList();
            Assert.Equal(6, await new NoticeEmbeddingRepository(context).SaveAsync("bge-m3", vectors, Ct, withDescription: true));
        }

        await using var api = CreateApi(connection);
        using var client = api.CreateClient().WithToken();
        using var unreadyTitle = await client.GetAsync("/notices/100001-2026/similar", Ct);
        Assert.Equal(HttpStatusCode.Conflict, unreadyTitle.StatusCode);

        var matches = await client.GetFromJsonAsync<SimilarNotice[]>(
            "/notices/100001-2026/similar?variant=title-description&publishedFrom=2026-12-01&publishedTo=2026-12-31"
            + "&deadlineFrom=2027-01-10&deadlineTo=2027-01-31&region=" + Uri.EscapeDataString("śląskie"), Ct);

        var match = Assert.Single(matches!);
        Assert.Equal(valid.PublicationNumber, match.PublicationNumber);
        Assert.Contains("PL22A", match.PerformanceRegions!);
    }

    [Theory]
    [InlineData("/notices/invalid/similar", "publicationNumber")]
    [InlineData("/notices/100001-2026/similar?limit=0", "limit")]
    [InlineData("/notices/100001-2026/similar?limit=21", "limit")]
    public async Task Similar_InvalidParameters_ReturnValidationProblem(string url, string parameter)
    {
        await using var api = CreateApi("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
        using var client = api.CreateClient().WithToken();
        using var response = await client.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty(parameter, out _));
    }

    private static NoticeEmbedding Embedding(NoticeEntity row, float first, float second)
    {
        var vector = new float[NoticeEmbedding.Dimensions];
        vector[0] = first;
        vector[1] = second;
        return new NoticeEmbedding(row.Id, row.Title!, vector);
    }

    private static Notice Notice(
        string number,
        string? title = "Ogłoszenie",
        string? buyer = null,
        string? mainCpv = null,
        string[]? cpv = null,
        DateOnly? deadline = null,
        DateOnly? published = null) =>
        new(number, title, buyer, mainCpv, cpv ?? (mainCpv is null ? [] : [mainCpv]), published ?? Published, deadline, null);

    private static IEnumerable<string> Numbers(JsonElement response) =>
        response.GetProperty("notices").EnumerateArray().Select(n => n.GetProperty("publicationNumber").GetString()!);

    private static string QueryString(object filter) =>
        "?" + string.Join('&', filter.GetType().GetProperties().Select(p => $"{p.Name}={Uri.EscapeDataString((string)p.GetValue(filter)!)}"));

    private static WebApplicationFactory<Program> CreateApi(string connection, string environment = "Production") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment(environment);
            web.UseSetting("ConnectionStrings:tenderscout", connection);
            web.UseSetting("Embedding:Endpoint", "http://127.0.0.1:59998");
            web.UseSetting("Chat:Endpoint", "http://127.0.0.1:59999");
            web.UseTestIssuer();
        });

    private static async Task<JsonElement> GetAsync(string connection, string queryString)
    {
        await using var api = CreateApi(connection);
        using var client = api.CreateClient().WithToken();
        using var response = await client.GetAsync("/notices" + queryString, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<(int Total, int Count)> CountsAsync(string connection, string queryString)
    {
        var response = await GetAsync(connection, queryString);
        return (response.GetProperty("total").GetInt32(), response.GetProperty("notices").GetArrayLength());
    }

    /// <summary>The API points at a port where no database listens, so a query would end in 500, not 400.</summary>
    private static async Task<JsonElement> GetProblemAsync(string queryString, string environment)
    {
        await using var api = CreateApi("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1", environment);
        using var client = api.CreateClient().WithToken();
        using var response = await client.GetAsync("/notices" + queryString, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>A new database with these notices and one document for each given publication number.</summary>
    private async Task<string> SeedAsync(Notice[] notices, string[] documentTenders)
    {
        var connection = await database.CreateIsolatedDatabaseAsync();
        await using var dbContext = database.CreateDbContext(connection);
        dbContext.Notices.AddRange(notices.Select(n => NoticeEntity.Create(n, DateTimeOffset.UnixEpoch)));
        dbContext.Documents.AddRange(documentTenders.Select((number, i) => DocumentEntity.Create(
            new TenderDocument($"swz-{i:000}", number, "swz", $"{number}/swz-{i}.pdf", new string('0', 64), null),
            DateTimeOffset.UnixEpoch)));
        await dbContext.SaveChangesAsync(Ct);
        return connection;
    }
}
