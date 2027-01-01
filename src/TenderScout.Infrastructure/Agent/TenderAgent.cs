using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Answering;
using TenderScout.Infrastructure.Tools;

namespace TenderScout.Infrastructure.Agent;

/// <summary>
/// Answers a question that needs several searches, in two phases. First the model calls the tools of
/// <see cref="TenderTools"/>, within fixed limits, and the notices and passages they return are kept. Then one more
/// call answers from a numbered list of those sources, as <c>/ask</c> does, so every source in the response was
/// returned by a tool and none was written by the model. The limits and prompts are recorded in ADR-0006.
/// </summary>
public sealed partial class TenderAgent(
    TenderTools tools,
    IChatClient chatClient,
    IOptions<AgentOptions> options,
    TimeProvider timeProvider,
    ILogger<TenderAgent> logger)
{
    /// <summary>Requests to the model while gathering. The tool calls of the last reply are still run.</summary>
    internal const int MaxRoundTrips = 4;

    internal const int MaxToolCalls = 12;

    internal const int MaxNotices = 25;

    internal const int MaxPassages = 12;

    /// <summary>Holds the largest answering call: 25 notices and 12 passages of up to 1200 characters.</summary>
    internal const int ContextTokens = 12288;

    /// <summary>A gathering reply is a few tool calls or one word.</summary>
    internal const int MaxGatheringTokens = 512;

    /// <summary>What the model is told when a tool fails for a reason that is not its arguments.</summary>
    internal const string ToolFailure = "The tool failed. Call another tool or stop.";

    /// <summary>
    /// {0} is today's date in Poland and {1} its day of the week; {2} and {3} are the Monday and Sunday of this week,
    /// {4} and {5} those of next week.
    /// </summary>
    internal const string GatheringPrompt = """
        Zbierasz informacje potrzebne do odpowiedzi na pytanie o polskie zamówienia publiczne.
        Dzisiaj jest {0:yyyy-MM-dd} ({1}). Tydzień trwa od poniedziałku do niedzieli: ten tydzień to {2:yyyy-MM-dd} – {3:yyyy-MM-dd}, a przyszły tydzień to {4:yyyy-MM-dd} – {5:yyyy-MM-dd}, oba dni graniczne włącznie. Pozostałe daty i okresy z pytania licz od dzisiejszej daty.
        Używaj narzędzi, żeby znaleźć ogłoszenia i fragmenty dokumentów przetargowych:
        - Zapytania pisz po polsku, krótko, samymi słowami kluczowymi, bez numeru ogłoszenia.
        - Ogłoszeń szukaj jednym lub dwoma najbardziej charakterystycznymi słowami z pytania. Każde słowo zapytania musi wystąpić w tytule ogłoszenia albo w nazwie zamawiającego, także wewnątrz dłuższego słowa, więc podawaj początek słowa bez końcówki: "podręcznik" znajdzie też "podręczniki" i "podręczników".
        - Kod CPV podawaj tylko wtedy, gdy pytanie go podaje. Nigdy go nie wymyślaj.
        - Numer ogłoszenia z pytania, na przykład 123456-2026, przekaż w parametrze publicationNumber.
        - Gdy pytanie opisuje przetarg nazwą lub zamawiającym, najpierw znajdź jego ogłoszenie i poczekaj na wynik. Dopiero w następnej odpowiedzi szukaj w dokumentach, z numerem ogłoszenia odczytanym z tego wyniku.
        - Wywołanie, które potrzebuje wartości z wyniku innego wywołania, zrób dopiero wtedy, gdy ten wynik już masz. Nigdy nie wpisuj w parametr opisu, tekstu zastępczego ani zgadywanej wartości.
        - Gdy narzędzie odpowie, że parametr jest błędny, przeczytaj komunikat i wywołaj narzędzie jeszcze raz z poprawioną wartością. Odrzucone wywołanie to nie to samo co brak wyników i nie jest powodem, żeby kończyć.
        - Używaj tylko parametrów opisanych w narzędziu. Nie podawaj parametru limit, jeśli pytanie nie prosi o konkretną liczbę wyników.
        Nie odpowiadaj na pytanie z własnej wiedzy: odpowiedź powstanie w następnym kroku wyłącznie z wyników narzędzi.
        Gdy masz już to, czego wymaga pytanie, albo narzędzia nic nie znajdują, napisz jedno słowo: GOTOWE.
        """;

    internal const string AnsweringPrompt = $$"""
        Jesteś asystentem, który odpowiada na pytania o zamówienia publiczne.
        Odpowiadaj po polsku i wyłącznie na podstawie podanych źródeł: ogłoszeń i fragmentów dokumentów.
        Każde źródło dotyczy tylko ogłoszenia o numerze podanym przy tym źródle.
        Podobieństwo ogłoszeń pozwala polecić zamówienia o podobnym temacie. Warunki przetargu podawaj tylko wtedy, gdy są w źródłach.
        Gdy użytkownik prosi o listę podobnych ogłoszeń, w polu "answer" wypisz ich numery TED i tytuły od najwyższego podobieństwa.
        Podaj tyle pozycji, o ile prosi użytkownik, lub wszystkie dostępne, gdy jest ich mniej. W "citations" uwzględnij każde wymienione ogłoszenie.
        W polu "citations" podaj numery źródeł z nawiasów kwadratowych, na których opierasz odpowiedź, a nie numery stron ani ogłoszeń.
        Jeśli źródła nie zawierają odpowiedzi, zwróć pustą listę "citations".
        Zwróć wyłącznie JSON zgodny ze schematem: {{QuestionAnswerer.AnswerSchema}}
        """;

    internal static readonly TimeSpan GatheringLimit = TimeSpan.FromSeconds(120);

    private static readonly TimeZoneInfo Poland = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");

    private static readonly string[] DaysOfWeek = ["niedziela", "poniedziałek", "wtorek", "środa", "czwartek", "piątek", "sobota"];

    /// <exception cref="Exception">A model could not be reached; see <see cref="QuestionAnswerer.IsUnavailable"/>.</exception>
    public async Task<AgentResponse> AskAsync(string question, CancellationToken cancellationToken, bool canFindSimilarNotices = false)
    {
        var started = timeProvider.GetTimestamp();
        var run = new Run();
        var outcome = "failed";
        try
        {
            await GatherAsync(question, run, canFindSimilarNotices, cancellationToken).ConfigureAwait(false);
            var response = await AnswerAsync(question, run, cancellationToken).ConfigureAwait(false);
            outcome = response.Refused ? "refused" : "answered";
            return response;
        }
        catch (Exception exception) when (QuestionAnswerer.IsUnavailable(exception, cancellationToken))
        {
            outcome = "unavailable";
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            var elapsedMs = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
            LogRun(
                logger, outcome, run.RoundTrips, run.ToolCalls.Count, run.LimitReached,
                run.Notices.Count + run.Passages.Count, run.SourcesUsed, elapsedMs);
        }
    }

    /// <summary>Lets the model call tools until it stops asking, or until a limit ends the gathering.</summary>
    private async Task GatherAsync(string question, Run run, bool canFindSimilarNotices, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), Poland).DateTime);

        // The model is given the dates of this week and the next, so it does not have to count them.
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var instructions = string.Format(
            CultureInfo.InvariantCulture, GatheringPrompt, today, DaysOfWeek[(int)today.DayOfWeek], monday, monday.AddDays(6), monday.AddDays(7), monday.AddDays(13));
        if (canFindSimilarNotices)
        {
            instructions += "\nGdy użytkownik prosi o ogłoszenia podobne do konkretnego przetargu, użyj find_similar_notices z jego numerem i variant=title-description. "
                + "Jeśli znasz tylko jego tytuł, najpierw ustal numer przez search_notices. Region i daty przekaż bezpośrednio do find_similar_notices. "
                + "Dla otwartych ofert ustaw deadlineFrom na dzisiejszą datę. Dla województwa śląskiego ustaw region na PL22. "
                + "Jeśli wybrany wariant jest niedostępny, możesz ponowić wywołanie z variant=title i tymi samymi filtrami.";
        }

        List<ChatMessage> messages = [new(ChatRole.System, instructions), new(ChatRole.User, question)];
        var chatOptions = new ChatOptions
        {
            ModelId = options.Value.Model,
            Temperature = 0,
            MaxOutputTokens = MaxGatheringTokens,
            Tools = [.. tools.AsFunctions().Where(tool => canFindSimilarNotices || tool.Name != TenderTools.FindSimilarNoticesName)],
            AdditionalProperties = new() { ["num_ctx"] = ContextTokens },
        };

        // The framework's client runs the loop: it sends each tool result back until the model asks for no tool.
        // Neither wrapper is disposed, because that would dispose the shared chat client.
        DateOnly? openDeadlineFrom = canFindSimilarNotices && OpenDeadlineRequest().IsMatch(question) ? today : null;
        var gatherer = new FunctionInvokingChatClient(new RoundTrips(chatClient, run, logger, openDeadlineFrom))
        {
            FunctionInvoker = (context, token) => InvokeAsync(context, run, token),
        };

        using var deadline = new CancellationTokenSource(GatheringLimit, timeProvider);
        using var gathering = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await gatherer.GetResponseAsync(messages, chatOptions, gathering.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Out of time: whatever was in flight is abandoned and the answer uses what was found until now.
            run.LimitReached = true;
        }

        if (run.Unavailable is not null)
        {
            ExceptionDispatchInfo.Throw(run.Unavailable);
        }
    }

    /// <summary>Runs one tool call for the model, keeps the sources it returns and records the call.</summary>
    private async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, Run run, CancellationToken cancellationToken)
    {
        run.RecordUnknown(logger, before: context.CallContent);
        var started = timeProvider.GetTimestamp();
        var failed = true;
        Exception? failure = null;
        Exception? rejected = null;
        try
        {
            var result = await context.Function.InvokeAsync(context.Arguments, cancellationToken).ConfigureAwait(false);
            run.Keep((JsonElement)result!);
            failed = false;
            return result;
        }
        catch (McpException exception) when (exception.InnerException is { } cause && QuestionAnswerer.IsUnavailable(cause, cancellationToken))
        {
            // The embedding model is down: the run ends as unavailable instead of answering without the documents.
            failure = run.Unavailable = cause;
            context.Terminate = true;
            return ToolFailure;
        }
        catch (McpException exception)
        {
            // The tool's own message names the parameter and the rule, so the model can correct the call.
            rejected = exception;
            return exception.Message;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failure = exception;
            return ToolFailure;
        }
        finally
        {
            // The failure is answered to the model instead of thrown, so the framework's span of this tool execution
            // would end as a success; it gets the error status and type, without the message.
            if ((failure ?? rejected) is { } error)
            {
                Activity.Current?.SetStatus(ActivityStatusCode.Error).SetTag("error.type", error.GetType().FullName);
            }

            run.Record(logger, failure, context.CallContent, (long)timeProvider.GetElapsedTime(started).TotalMilliseconds, failed);
        }
    }

    /// <summary>One call without tools that answers from the numbered sources and says which numbers it used.</summary>
    private async Task<AgentResponse> AnswerAsync(string question, Run run, CancellationToken cancellationToken)
    {
        var notices = run.Notices.Take(MaxNotices).ToList();
        var passages = run.Passages.Take(MaxPassages).ToList();
        run.SourcesUsed = notices.Count + passages.Count;
        var refusal = new AgentResponse(true, QuestionAnswerer.RefusalMessage, [], [], run.LimitReached, run.ToolCalls);
        if (run.SourcesUsed == 0)
        {
            return refusal;
        }

        var chatOptions = QuestionAnswerer.CreateChatOptions();
        chatOptions.ModelId = options.Value.Model;
        chatOptions.AdditionalProperties!["num_ctx"] = ContextTokens;
        var response = await chatClient
            .GetResponseAsync(BuildAnsweringMessages(question, notices, passages, run.TitleSimilarities), chatOptions, cancellationToken)
            .ConfigureAwait(false);

        var reply = QuestionAnswerer.Parse(response.Text);
        var numbers = (reply?.Citations ?? []).Where(n => n >= 1 && n <= run.SourcesUsed).ToHashSet();
        if (numbers.Count == 0 || string.IsNullOrWhiteSpace(reply?.Answer))
        {
            if (notices.Count > 0 && run.ToolCalls is [{ Name: TenderTools.FindSimilarNoticesName, Failed: false }])
            {
                var matches = string.Join('\n', notices.Select(notice => $"- {notice.PublicationNumber} — {notice.Title}"));
                return new AgentResponse(
                    false, $"Najbardziej podobne ogłoszenia\n{matches}", [], notices, run.LimitReached, run.ToolCalls);
            }

            return refusal;
        }

        // Notices are numbered first, then passages; the response follows that order, not the model's.
        return new AgentResponse(
            false,
            reply.Answer,
            [.. passages.Where((_, i) => numbers.Contains(notices.Count + i + 1)).Select(p => new Citation(p.DocId, p.PublicationNumber, p.Page, p.Text))],
            [.. notices.Where((_, i) => numbers.Contains(i + 1))],
            run.LimitReached,
            run.ToolCalls);
    }

    private static List<ChatMessage> BuildAnsweringMessages(
        string question,
        List<NoticeSummary> notices,
        List<Passage> passages,
        Dictionary<(string Match, string ComparedTo), (double Score, IReadOnlyList<string>? Regions)> titleSimilarities)
    {
        var prompt = new StringBuilder().Append("Pytanie: ").AppendLine(question).AppendLine().AppendLine("Źródła:");
        var number = 0;
        foreach (var n in notices)
        {
            prompt.AppendLine(CultureInfo.InvariantCulture, $"[{++number}] ogłoszenie {n.PublicationNumber}: tytuł: {n.Title ?? "brak"}; zamawiający: {n.BuyerName ?? "brak"}; główny kod CPV: {n.MainCpvCode ?? "brak"}; opublikowano: {n.PublicationDate:yyyy-MM-dd}; termin składania ofert: {n.SubmissionDeadline?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "brak"}");
            foreach (var (pair, match) in titleSimilarities.Where(entry => entry.Key.Match == n.PublicationNumber))
            {
                prompt.AppendLine(CultureInfo.InvariantCulture, $"Podobieństwo do ogłoszenia {pair.ComparedTo}: {match.Score:F4}");
                if (match.Regions is { Count: > 0 } regions)
                {
                    prompt.Append("Miejsce realizacji (NUTS): ").AppendJoin(", ", regions).AppendLine();
                }
            }

            prompt.AppendLine();
        }

        foreach (var p in passages)
        {
            prompt.AppendLine(CultureInfo.InvariantCulture, $"[{++number}] dokument {p.DocId}, ogłoszenie {p.PublicationNumber}, strona {p.Page}")
                .AppendLine(p.Text)
                .AppendLine();
        }

        return [new(ChatRole.System, AnsweringPrompt), new(ChatRole.User, prompt.ToString())];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent tool call {Tool} with {Arguments} took {DurationMs} ms; failed: {Failed}")]
    private static partial void LogToolCall(ILogger logger, Exception? exception, string tool, string arguments, long durationMs, bool failed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent run {Outcome}: {RoundTrips} round trips, {ToolCalls} tool calls, limit reached: {LimitReached}, sources gathered: {SourcesGathered}, used: {SourcesUsed}, {DurationMs} ms")]
    private static partial void LogRun(ILogger logger, string outcome, int roundTrips, int toolCalls, bool limitReached, int sourcesGathered, int sourcesUsed, long durationMs);

    /// <summary>What one run has gathered and done so far.</summary>
    private sealed class Run
    {
        public List<NoticeSummary> Notices { get; } = [];

        public List<Passage> Passages { get; } = [];

        public Dictionary<(string Match, string ComparedTo), (double Score, IReadOnlyList<string>? Regions)> TitleSimilarities { get; } = [];

        public List<AgentToolCall> ToolCalls { get; } = [];

        /// <summary>The calls of the model's last reply that are not yet in <see cref="ToolCalls"/>, in its order.</summary>
        public Queue<FunctionCallContent> Pending { get; set; } = new();

        public int RoundTrips { get; set; }

        public bool LimitReached { get; set; }

        public int SourcesUsed { get; set; }

        /// <summary>Why a model could not be reached during a tool call.</summary>
        public Exception? Unavailable { get; set; }

        /// <summary>
        /// Keeps the notices and passages of a tool result, each once, in the order they first came. A notice is the
        /// same when its publication number is; a passage only when document, tender, page and text all are.
        /// </summary>
        public void Keep(JsonElement toolResult)
        {
            var sources = toolResult.Deserialize<Sources>(TenderTools.SerializerOptions)!;
            foreach (var notice in (sources.Notices ?? []).Append(sources.Notice).OfType<NoticeSummary>())
            {
                KeepNotice(notice);
            }

            foreach (var match in sources.SimilarNotices ?? [])
            {
                KeepNotice(new NoticeSummary(
                    match.PublicationNumber, match.Title, match.BuyerName, match.MainCpvCode,
                    match.PublicationDate, match.SubmissionDeadline, match.Link is null ? null : new Uri(match.Link)));
                TitleSimilarities.TryAdd((match.PublicationNumber, sources.ComparedTo!), (match.Similarity, match.PerformanceRegions));
            }

            Passages.AddRange((sources.Passages ?? []).Except(Passages));
        }

        private void KeepNotice(NoticeSummary notice)
        {
            if (!Notices.Exists(n => n.PublicationNumber == notice.PublicationNumber))
            {
                Notices.Add(notice);
            }
        }

        /// <summary>
        /// Lists, as failed, the calls the last reply holds before <paramref name="before"/>, or all that are left
        /// of it. They name tools that do not exist: the framework answers those by itself and does not pass them
        /// on, so they are listed here, where they stand in the reply.
        /// </summary>
        public void RecordUnknown(ILogger logger, FunctionCallContent? before = null)
        {
            while (Pending.TryDequeue(out var call) && !ReferenceEquals(call, before))
            {
                Record(logger, null, call, 0, failed: true);
            }
        }

        public void Record(ILogger logger, Exception? failure, FunctionCallContent call, long durationMs, bool failed)
        {
            JsonElement? arguments = call.Arguments is null ? null : JsonSerializer.SerializeToElement(call.Arguments);
            ToolCalls.Add(new AgentToolCall(call.Name, arguments, durationMs, failed));
            var argumentsText = arguments?.GetRawText() ?? "null";
            LogToolCall(logger, failure, call.Name, argumentsText, durationMs, failed);
        }

        /// <summary>The fields of tool results that carry sources or describe a match.</summary>
        private sealed record Sources(
            List<NoticeSummary>? Notices,
            NoticeSummary? Notice,
            List<Passage>? Passages,
            List<SimilarNotice>? SimilarNotices,
            string? ComparedTo);
    }

    [GeneratedRegex(@"\b(?:(?:nadal|wciąż|jeszcze)\s+można\s+(?:złożyć|składać)\s+ofert\w*|(?:tylko|wyłącznie)\s+otwarte\s+(?:przetargi|ogłoszenia|postępowania))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenDeadlineRequest();

    /// <summary>
    /// Sits between the function-invoking client and the model: counts the requests and the tool calls the model
    /// asks for, and ends the gathering at either limit.
    /// </summary>
    private sealed class RoundTrips(IChatClient inner, Run run, ILogger logger, DateOnly? openDeadlineFrom) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            run.RecordUnknown(logger);
            if (run.LimitReached || run.RoundTrips == MaxRoundTrips)
            {
                // The last reply was the last one allowed, or asked for too many tool calls. The calls it was
                // allowed were run; the model is not asked again.
                run.LimitReached = true;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty));
            }

            run.RoundTrips++;
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

            // Every call the reply asks for, also to a tool that does not exist, takes one of the run's tool calls,
            // in the reply's order. Calls over the limit are taken out of the reply, so nothing runs or answers them.
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            var excess = calls.Skip(MaxToolCalls - run.ToolCalls.Count).ToList();
            if (excess.Count > 0)
            {
                run.LimitReached = true;
                foreach (var message in response.Messages)
                {
                    message.Contents = [.. message.Contents.Except(excess)];
                }
            }

            run.Pending = new(calls.Except(excess));
            if (openDeadlineFrom is { } today)
            {
                foreach (var call in run.Pending.Where(call => call.Name == TenderTools.FindSimilarNoticesName && call.Exception is null))
                {
                    ApplyOpenDeadline(call, today);
                }
            }

            return response;
        }

        private static void ApplyOpenDeadline(FunctionCallContent call, DateOnly today)
        {
            const string filter = "deadlineFrom";
            if (call.Arguments is not { } arguments)
            {
                return;
            }

            arguments.TryGetValue(filter, out var value);
            var date = value switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null,
            };
            if (value is null or JsonElement { ValueKind: JsonValueKind.Null }
                || (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                    && from < today))
            {
                call.Arguments = new Dictionary<string, object?>(arguments)
                {
                    [filter] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                };
            }
        }
    }
}
