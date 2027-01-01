using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Agent;
using TenderScout.Infrastructure.Persistence;
using TenderScout.Infrastructure.Tools;
using TenderScout.IntegrationTests.Security;
using TenderScout.IntegrationTests.Tools;

namespace TenderScout.IntegrationTests.Agent;

/// <summary>The agent offers the model the tools of the MCP host and runs them in process.</summary>
public sealed class AgentToolsTests(PostgresFixture database)
{
    private static readonly Notice Servers = new(
        "111111-2026", "Dostawa serwerów", null, "48820000", ["48820000"], new DateOnly(2026, 11, 2), null, null);

    private static readonly DocumentToolTests.Chunk Deposit = new("111111-2026", "swz-a", 3, "Wadium wynosi 10 000 zł.", DocumentToolTests.Vector(1, 0));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Model_IsOfferedExactlyTheToolsOfTheMcpContract()
    {
        var contract = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Tools", "tool-contract.json"), Ct))!.AsArray();
        await using var agent = new AgentTestHost(database.ConnectionString);
        agent.Chat.Text();

        await agent.AskAsync();

        var offered = agent.Chat.Requests[0].Options!.Tools!.Cast<AIFunction>().ToList();
        Assert.Equal(contract.Select(t => (string)t!["name"]!).Order(), offered.Select(f => f.Name).Order());
        foreach (var function in offered)
        {
            var listed = new JsonObject
            {
                ["name"] = function.Name,
                ["description"] = function.Description,
                ["inputSchema"] = JsonNode.Parse(function.JsonSchema.GetRawText()),
            };
            Assert.True(JsonNode.DeepEquals(contract.Single(t => (string)t!["name"]! == function.Name), listed), $"{function.Name} differs from tool-contract.json. Offered: {listed}");
        }
    }

    [Fact]
    public async Task ToolResults_ReachTheModelAsTheJsonTheMcpHostReturns()
    {
        var connection = await AgentTestHost.SeedAsync(database, [Servers], Deposit);
        (string Tool, object Arguments)[] calls =
        [
            ("search_notices", new { }),
            ("search_notices", new { query = "nieistniejące" }),
            ("get_notice", new { publicationNumber = "111111-2026" }),
            ("get_notice", new { publicationNumber = "999999-2026" }),
            ("find_similar_notices", new { publicationNumber = "111111-2026" }),
            ("search_tender_documents", new { query = "wadium" }),
        ];
        await using var agent = new AgentTestHost(connection);
        agent.Chat.Calls(calls).Text().Answer("Odpowiedź.", 1);
        await using var mcp = await McpTestHost.StartAsync(connection, agent.Generator);

        await agent.AskAsync();

        for (var i = 0; i < calls.Length; i++)
        {
            var fromMcp = McpTestHost.Text(await mcp.CallAsync(calls[i].Tool, calls[i].Arguments));
            Assert.True(
                JsonNode.DeepEquals(JsonNode.Parse(fromMcp), JsonNode.Parse(agent.Chat.ToolResult($"call-{i + 1}"))),
                $"{calls[i].Tool}: the model got {agent.Chat.ToolResult($"call-{i + 1}")}, the MCP host returns {fromMcp}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SimilarNoticeQuestion_UsesStoredMatchesAsCitableSources(bool modelCitesMatch)
    {
        var similar = Servers with { PublicationNumber = "222222-2026", Title = "Serwis serwerów" };
        var connection = await AgentTestHost.SeedAsync(database, [Servers, similar]);
        await using (var context = database.CreateDbContext(connection))
        {
            var rows = await context.Notices.ToListAsync(Ct);
            var vector = DocumentToolTests.Vector(1, 0);
            var embeddings = rows.Select(row => new NoticeEmbedding(row.Id, row.Title!, vector)).ToList();
            Assert.Equal(2, await new NoticeEmbeddingRepository(context).SaveAsync("bge-m3", embeddings, Ct));
        }

        await using var agent = new AgentTestHost(connection);
        var arguments = new { publicationNumber = Servers.PublicationNumber, limit = 1 };
        agent.Chat.Calls(("find_similar_notices", arguments)).Text();
        if (modelCitesMatch)
        {
            agent.Chat.Answer("Podobne ogłoszenie to Serwis serwerów.", 1);
        }
        else
        {
            agent.Chat.Answer("Brak wyników.");
        }

        var answer = await agent.AskAsync($"Znajdź jedno ogłoszenie podobne do {Servers.PublicationNumber}.");

        Assert.False(answer.Refused);
        var call = Assert.Single(answer.ToolCalls);
        Assert.Equal("find_similar_notices", call.Name);
        Assert.False(call.Failed);
        Assert.Equal(Servers.PublicationNumber, call.Arguments!.Value.GetProperty("publicationNumber").GetString());
        Assert.Equal(similar.PublicationNumber, Assert.Single(answer.Notices).PublicationNumber);
        Assert.Contains(similar.Title!, answer.Answer, StringComparison.Ordinal);
        Assert.Empty(agent.Generator.Calls);
        Assert.Contains("find_similar_notices", agent.Chat.Requests[0].Messages.First().Text, StringComparison.Ordinal);
        var sources = agent.Chat.Requests[^1].Messages.Last().Text;
        Assert.Contains($"[1] ogłoszenie {similar.PublicationNumber}", sources, StringComparison.Ordinal);
        Assert.Contains($"Podobieństwo do ogłoszenia {Servers.PublicationNumber}: 1.0000", sources, StringComparison.Ordinal);

        await using var mcp = await McpTestHost.StartAsync(connection, agent.Generator);
        var result = await mcp.CallAsync<SimilarNoticeToolResult>("find_similar_notices", arguments);
        Assert.Equal(similar.PublicationNumber, Assert.Single(result.SimilarNotices).PublicationNumber);
        Assert.Empty(agent.Generator.Calls);
    }

    [Fact]
    public async Task SimilarNoticeTool_RequiresNoticesReadInTheAgent()
    {
        await using var agent = new AgentTestHost(database.ConnectionString);
        agent.Chat.Calls(("find_similar_notices", new { publicationNumber = "111111-2026" })).Text();
        using var client = agent.CreateClient(TestIssuer.Token(Scopes.DocumentsAsk));
        using var response = await client.PostAsJsonAsync("/agent", new { question = "Znajdź ogłoszenie podobne do 111111-2026." }, Ct);
        response.EnsureSuccessStatusCode();

        var answer = (await response.Content.ReadFromJsonAsync<AgentResponse>(Ct))!;
        Assert.True(answer.Refused);
        Assert.True(Assert.Single(answer.ToolCalls).Failed);
        Assert.DoesNotContain(agent.Chat.Requests[0].Options!.Tools!.OfType<AIFunction>(), tool => tool.Name == "find_similar_notices");
    }

    [Theory]
    [InlineData(null, "2026-11-13")]
    [InlineData("2026-11-12", "2026-11-13")]
    [InlineData("2026-11-16", "2026-11-16")]
    public async Task SimilarNoticeQuestion_KeepsOpenDeadlineEvenIfModelOmitsIt(string? modelDeadline, string effectiveDeadline)
    {
        var metadata = new NoticeSearchMetadata("Dostawa serwerów", ["PL2", "PL22"]);
        var expired = Servers with
        {
            PublicationNumber = "222222-2026",
            SubmissionDeadline = new DateOnly(2026, 11, 12),
            SearchMetadata = metadata,
        };
        var open = expired with { PublicationNumber = "333333-2026", SubmissionDeadline = new DateOnly(2026, 11, 20) };
        var connection = await AgentTestHost.SeedAsync(database, [Servers with { SearchMetadata = metadata }, expired, open]);
        await using (var context = database.CreateDbContext(connection))
        {
            var stored = await context.Notices.ToListAsync(Ct);
            var vectors = stored.Select(n => new NoticeEmbedding(n.Id, n.Title!, DocumentToolTests.Vector(1, 0), n.ShortDescription)).ToList();
            Assert.Equal(3, await new NoticeEmbeddingRepository(context).SaveAsync("bge-m3", vectors, Ct, withDescription: true));
        }

        await using var agent = new AgentTestHost(connection);
        var arguments = new Dictionary<string, object?>
        {
            ["publicationNumber"] = Servers.PublicationNumber,
            ["region"] = "PL22",
            ["variant"] = "title-description",
        };
        if (modelDeadline is not null)
        {
            arguments["deadlineFrom"] = modelDeadline;
        }

        agent.Chat.Calls(("find_similar_notices", arguments)).Text().Answer("Jest podobne ogłoszenie.", 1);
        var answer = await agent.AskAsync($"Znajdź ogłoszenia podobne do {Servers.PublicationNumber}, na które nadal można złożyć ofertę.");

        var call = Assert.Single(answer.ToolCalls);
        Assert.False(call.Failed);
        Assert.Equal(effectiveDeadline, call.Arguments!.Value.GetProperty("deadlineFrom").GetString());
        Assert.Equal(open.PublicationNumber, Assert.Single(answer.Notices).PublicationNumber);
    }

    [Fact]
    public async Task InvalidArguments_ReachTheModelAsTheToolsOwnMessage_AndItCanCorrectTheCall()
    {
        await using var agent = new AgentTestHost(await AgentTestHost.SeedAsync(database, [Servers]));
        agent.Chat
            .Calls(("search_notices", new { limit = 99 }))
            .Calls(("search_notices", new { limit = 5 }))
            .Text()
            .Answer("Jest jedno ogłoszenie.", 1);

        var response = await agent.AskAsync();

        Assert.Contains("limit must be between 1 and 25", agent.Chat.ToolResult("call-1"), StringComparison.Ordinal);
        Assert.Equal([true, false], response.ToolCalls.Select(c => c.Failed));
        Assert.Equal("111111-2026", Assert.Single(response.Notices).PublicationNumber);
    }

    [Fact]
    public async Task UnexpectedToolFailure_ReachesTheModelAsOneGeneralSentence_AndTheRunGoesOn()
    {
        await using var agent = new AgentTestHost(await AgentTestHost.SeedAsync(database, [Servers], Deposit));
        agent.Generator.Transform = _ => throw new InvalidOperationException("SELECT secret FROM models at 192.0.2.77");
        agent.Chat
            .Calls(("search_tender_documents", new { query = "wadium" }))
            .Calls(("get_notice", new { publicationNumber = "111111-2026" }))
            .Text()
            .Answer("Jest takie ogłoszenie.", 1);

        var response = await agent.PostAsync(new { question = AgentTestHost.Question });

        Assert.Equal(JsonSerializer.Serialize(TenderAgent.ToolFailure), agent.Chat.ToolResult("call-1"));
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("192.0.2.77", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
        var answer = JsonSerializer.Deserialize<AgentResponse>(body, JsonSerializerOptions.Web)!;
        Assert.Equal([true, false], answer.ToolCalls.Select(c => c.Failed));
        Assert.False(answer.Refused);
    }

    [Fact]
    public async Task UnknownTool_AndUnreadableArguments_AreFailedCalls_AndTheRunGoesOn()
    {
        await using var agent = new AgentTestHost(await AgentTestHost.SeedAsync(database, [Servers]));
        agent.Chat
            .Calls(("get_tender_terms", new { publicationNumber = "111111-2026" }))
            .CallWithUnreadableArguments("get_notice")
            .Calls(("get_notice", new { publicationNumber = "111111-2026" }))
            .Text()
            .Answer("Jest takie ogłoszenie.", 1);

        var response = await agent.AskAsync();

        Assert.Contains("get_tender_terms", agent.Chat.ToolResult("call-1"), StringComparison.Ordinal);
        Assert.Equal(JsonSerializer.Serialize(TenderAgent.ToolFailure), agent.Chat.ToolResult("call-2"));
        Assert.Equal(
            [("get_tender_terms", true), ("get_notice", true), ("get_notice", false)],
            response.ToolCalls.Select(c => (c.Name, c.Failed)));
        Assert.Equal("111111-2026", response.ToolCalls[0].Arguments!.Value.GetProperty("publicationNumber").GetString());
        Assert.Null(response.ToolCalls[1].Arguments);
        Assert.False(response.LimitReached);
    }
}
