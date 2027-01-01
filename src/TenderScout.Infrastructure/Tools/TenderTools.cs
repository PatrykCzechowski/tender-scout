using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Answering;
using TenderScout.Infrastructure.Embeddings;
using TenderScout.Infrastructure.Persistence;

namespace TenderScout.Infrastructure.Tools;

/// <summary>The notices <c>search_notices</c> found, newest publication first.</summary>
public sealed record NoticeSearchResult(IReadOnlyList<NoticeSummary> Notices);

/// <summary>A notice in a list: every field of <see cref="Notice"/> except the full list of CPV codes.</summary>
public sealed record NoticeSummary(
    string PublicationNumber,
    string? Title,
    string? BuyerName,
    string? MainCpvCode,
    DateOnly PublicationDate,
    DateOnly? SubmissionDeadline,
    Uri? Link);

/// <summary>The answer of <c>get_notice</c>: the notice, or <c>found: false</c> with a message.</summary>
public sealed record NoticeResult(bool Found, Notice? Notice, string? Message);

/// <summary>Title matches of a source notice, or the reason why that notice could not be used.</summary>
public sealed record SimilarNoticeToolResult(
    string ComparedTo,
    bool Found,
    bool Ready,
    IReadOnlyList<SimilarNotice> SimilarNotices,
    string? Message);

/// <summary>The passages <c>search_tender_documents</c> found, best first.</summary>
public sealed record PassageSearchResult(IReadOnlyList<Passage> Passages);

/// <summary>A stored chunk of a tender document, as it is stored.</summary>
public sealed record Passage(string DocId, string PublicationNumber, int Page, string Text);

/// <summary>
/// The tools a model can call to read notices and tender documents. Name, description, parameters, validation and
/// result of each tool are defined here and nowhere else: the MCP host only serves them, and other code in the
/// solution can call the same methods directly. They only read.
/// </summary>
/// <remarks>
/// Invalid input and an unreachable embedding model are reported with <see cref="McpException"/>, the one exception
/// whose message is passed on to the caller, so a model can correct its call. The scope on each tool is what a
/// caller of the MCP host needs. In-process callers control which functions they expose to their model.
/// </remarks>
[McpServerToolType]
public sealed partial class TenderTools(
    NoticeQueries notices,
    NoticeEmbeddingRepository noticeEmbeddings,
    ChunkEmbeddingRepository chunks,
    IEmbeddingGenerator<string, Embedding<float>> generator,
    IOptions<EmbeddingOptions> embeddingOptions)
{
    internal const string FindSimilarNoticesName = "find_similar_notices";

    internal const int DefaultNoticeLimit = 10;
    internal const int MaxNoticeLimit = 25;
    internal const int MaxNoticeQueryLength = 200;

    internal const int DefaultPassageLimit = 5;
    internal const int MaxPassageLimit = 10;
    internal const int MaxDocumentQueryLength = 1000;

    private const string DateFormat = "yyyy-MM-dd";

    private static readonly Dictionary<string, string[]> PolishRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dolnośląskie"] = ["PL51"], ["kujawsko-pomorskie"] = ["PL61"], ["lubelskie"] = ["PL81"],
        ["lubuskie"] = ["PL43"], ["łódzkie"] = ["PL71"], ["małopolskie"] = ["PL21"],
        ["mazowieckie"] = ["PL91", "PL92"], ["opolskie"] = ["PL52"], ["podkarpackie"] = ["PL82"],
        ["podlaskie"] = ["PL84"], ["pomorskie"] = ["PL63"], ["śląskie"] = ["PL22"],
        ["świętokrzyskie"] = ["PL72"], ["warmińsko-mazurskie"] = ["PL62"], ["wielkopolskie"] = ["PL41"],
        ["zachodniopomorskie"] = ["PL42"],
    };

    /// <summary>
    /// The MCP defaults, except that a missing value is written as <c>null</c> instead of being left out, so every
    /// field of a result is always present.
    /// </summary>
    public static JsonSerializerOptions SerializerOptions { get; } =
        new(McpJsonUtilities.DefaultOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    /// <summary>
    /// The same tools as functions a chat client can call in process: the names of the MCP attributes, the
    /// descriptions and parameters of the methods, and results written with <see cref="SerializerOptions"/>.
    /// </summary>
    public IReadOnlyList<AIFunction> AsFunctions() =>
        [.. typeof(TenderTools).GetMethods()
            .Where(method => method.IsDefined(typeof(McpServerToolAttribute)))
            .Select(method => AIFunctionFactory.Create(method, this, new AIFunctionFactoryOptions
            {
                Name = method.GetCustomAttribute<McpServerToolAttribute>()!.Name,
                SerializerOptions = SerializerOptions,
            }))];

    [McpServerTool(Name = "search_notices", UseStructuredContent = true, ReadOnly = true)]
    [Authorize(Policy = Scopes.NoticesRead)]
    [Description(
        "Searches the stored public procurement notices (tender announcements) and returns them newest first, each " +
        "with its publication number, title, buyer, main CPV code, publication date, submission deadline and link. " +
        "Use it to find tenders by topic, buyer, CPV code or deadline; with no arguments it returns the newest " +
        "notices. It does not read tender documents: use search_tender_documents for their content.")]
    public async Task<NoticeSearchResult> SearchNoticesAsync(
        [Description(
            "Words that must all occur in the notice title or the buyer name. Write them in Polish, the language of " +
            "the notices, for example \"serwery Kraków\". A word also matches inside a longer word, so a word stem " +
            "finds its inflected forms. 1 to 200 characters.")]
        string? query = null,
        [Description(
            "The first 2 to 8 digits of a CPV code, for example 72 for IT services or 72000000. It is compared with " +
            "the main CPV code and with the other CPV codes of a notice.")]
        string? cpvPrefix = null,
        [Description(
            "Earliest submission deadline, a date as yyyy-MM-dd, for example 2026-12-01. Notices without a deadline " +
            "are left out.")]
        string? deadlineFrom = null,
        [Description(
            "Latest submission deadline, a date as yyyy-MM-dd, for example 2026-12-31. It must not be before " +
            "deadlineFrom. Notices without a deadline are left out.")]
        string? deadlineTo = null,
        [Description("Maximum number of notices to return, 1 to 25.")]
        int limit = DefaultNoticeLimit,
        CancellationToken cancellationToken = default)
    {
        var text = NoticeQuery(query);
        var prefix = CpvPrefix(cpvPrefix);
        var from = Date(deadlineFrom, nameof(deadlineFrom));
        var to = Date(deadlineTo, nameof(deadlineTo));
        CheckDeadlineRange(from, to);
        CheckLimit(limit, MaxNoticeLimit);

        var found = await notices.SearchAsync(text, prefix, from, to, limit, cancellationToken).ConfigureAwait(false);
        return new NoticeSearchResult([.. found.Select(n => new NoticeSummary(
            n.PublicationNumber, n.Title, n.BuyerName, n.MainCpvCode, n.PublicationDate, n.SubmissionDeadline, n.Link))]);
    }

    [McpServerTool(Name = "get_notice", UseStructuredContent = true, ReadOnly = true)]
    [Authorize(Policy = Scopes.NoticesRead)]
    [Description(
        "Returns one stored public procurement notice by its publication number: title, buyer, main CPV code and " +
        "all CPV codes, publication date, submission deadline and link. Use it when the publication number is " +
        "known, for example from search_notices. When no such notice is stored, found is false and message says so.")]
    public async Task<NoticeResult> GetNoticeAsync(
        [Description(
            "TED publication number of the notice: 1 to 6 digits, a hyphen and the 4-digit year, for example " +
            "123456-2026.")]
        string publicationNumber,
        CancellationToken cancellationToken = default)
    {
        var number = PublicationNumber(publicationNumber, nameof(publicationNumber))
            ?? throw new McpException($"{nameof(publicationNumber)} is required.");

        var notice = await notices.FindAsync(number, cancellationToken).ConfigureAwait(false);
        return notice is null
            ? new NoticeResult(false, null, $"No notice with the publication number {number} is stored.")
            : new NoticeResult(true, notice, null);
    }

    [McpServerTool(Name = FindSimilarNoticesName, UseStructuredContent = true, ReadOnly = true)]
    [Authorize(Policy = Scopes.NoticesRead)]
    [Description(
        "Finds notices similar to a known notice, best match first. Include any requested publication dates, " +
        "submission deadlines or region in this call. The filters are applied before semantic ranking.")]
    public async Task<SimilarNoticeToolResult> FindSimilarNoticesAsync(
        [Description("TED publication number of the source notice, for example 123456-2026.")]
        string publicationNumber,
        [Description("Maximum number of similar notices to return, 1 to 20.")]
        int limit = NoticeEmbeddingRepository.DefaultSimilarLimit,
        [Description("Embedding variant: title or title-description.")]
        string? variant = null,
        [Description("Earliest publication date, inclusive, in yyyy-MM-dd format.")]
        string? publishedFrom = null,
        [Description("Latest publication date, inclusive, in yyyy-MM-dd format.")]
        string? publishedTo = null,
        [Description("Earliest submission deadline, inclusive, in yyyy-MM-dd format. For open tenders use today's date.")]
        string? deadlineFrom = null,
        [Description("Latest submission deadline, inclusive, in yyyy-MM-dd format.")]
        string? deadlineTo = null,
        [Description("Place of performance as a Polish voivodeship name or NUTS code, e.g. śląskie or PL22.")]
        string? region = null,
        CancellationToken cancellationToken = default)
    {
        var number = PublicationNumber(publicationNumber, nameof(publicationNumber))
            ?? throw new McpException($"{nameof(publicationNumber)} is required.");
        CheckLimit(limit, NoticeEmbeddingRepository.MaxSimilarResults);

        var filters = SimilarityFilters(variant, publishedFrom, publishedTo, deadlineFrom, deadlineTo, region);
        var result = await noticeEmbeddings.FindSimilarAsync(number, embeddingOptions.Value.Model, limit, cancellationToken, filters)
            .ConfigureAwait(false);
        return result switch
        {
            null => new(number, false, false, [], $"No notice with the publication number {number} is stored."),
            { Ready: false } => new(number, true, false, [], "The source notice has no usable embedding for the selected variant and model."),
            _ => new(number, true, true, result.Notices, null),
        };
    }

    public static SimilarNoticeFilters SimilarityFilters(
        string? variant, string? publishedFrom, string? publishedTo, string? deadlineFrom, string? deadlineTo, string? region)
    {
        var withDescription = variant?.Trim() switch
        {
            null or "title" => false,
            "title-description" => true,
            _ => throw new McpException("variant must be title or title-description."),
        };
        var publicationStart = Date(publishedFrom, nameof(publishedFrom));
        var publicationEnd = Date(publishedTo, nameof(publishedTo));
        var deadlineStart = Date(deadlineFrom, nameof(deadlineFrom));
        var deadlineEnd = Date(deadlineTo, nameof(deadlineTo));
        if (publicationEnd < publicationStart)
        {
            throw new McpException("publishedTo must not be before publishedFrom.");
        }

        CheckDeadlineRange(deadlineStart, deadlineEnd);
        return new SimilarNoticeFilters(withDescription, publicationStart, publicationEnd, deadlineStart, deadlineEnd, ParseRegion(region));
    }

    private static string[]? ParseRegion(string? value)
    {
        var region = Trimmed(value, "region");
        if (region is null)
        {
            return null;
        }

        const string prefix = "województwo ";
        if (region.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            region = region[prefix.Length..].Trim();
        }

        if (PolishRegions.TryGetValue(region, out var regions))
        {
            return regions;
        }

        var code = region.ToUpperInvariant();
        return NutsRegionPattern().IsMatch(code)
            ? [code]
            : throw new McpException("region must be a Polish voivodeship name or a NUTS code such as PL22.");
    }

    [McpServerTool(Name = "search_tender_documents", UseStructuredContent = true, ReadOnly = true)]
    [Authorize(Policy = Scopes.DocumentsAsk)]
    [Description(
        "Searches the text of the stored tender documents, such as the specification of the terms of a tender " +
        "(SWZ), and returns the best matching passages, each with the document id, the publication number of its " +
        "tender, the page and the passage text. Use it for questions about the terms of a tender: the deposit, the " +
        "award criteria, deadlines or conditions for participation. It returns passages, not an answer, and it " +
        "returns the closest passages even when none of them answers the question.")]
    public async Task<PassageSearchResult> SearchTenderDocumentsAsync(
        [Description(
            "The question or search phrase. Write it in Polish, the language of the documents, for example " +
            "\"Jaka jest wysokość wadium?\". 1 to 1000 characters.")]
        string query,
        [Description(
            "Limits the search to the documents of one tender: its TED publication number, 1 to 6 digits, a hyphen " +
            "and the 4-digit year, for example 123456-2026.")]
        string? publicationNumber = null,
        [Description("Maximum number of passages to return, 1 to 10.")]
        int limit = DefaultPassageLimit,
        CancellationToken cancellationToken = default)
    {
        var text = Query(query, nameof(query), MaxDocumentQueryLength)
            ?? throw new McpException($"{nameof(query)} is required.");
        var number = PublicationNumber(publicationNumber, nameof(publicationNumber));
        CheckLimit(limit, MaxPassageLimit);

        ReadOnlyMemory<float> vector;
        try
        {
            vector = await generator.GenerateVectorAsync(text, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (QuestionAnswerer.IsUnavailable(exception, cancellationToken))
        {
            // Only the message reaches the caller; the cause stays in the server log.
            throw new McpException("The embedding model is unavailable, so the documents cannot be searched now.", exception);
        }

        var found = await chunks
            .HybridSearchAsync(text, vector, embeddingOptions.Value.Model, limit, number, cancellationToken)
            .ConfigureAwait(false);
        return new PassageSearchResult([.. found.Select(c => new Passage(c.DocId, c.PublicationNumber, c.PageNumber, c.Text))]);
    }

    // The filter rules of search_notices. GET /notices applies the same ones, so they are public; each returns the
    // trimmed or parsed value, or null when the filter was not given, and throws McpException with the message.

    public static string? NoticeQuery(string? value) => Query(value, "query", MaxNoticeQueryLength);

    public static string? CpvPrefix(string? value)
    {
        var prefix = Trimmed(value, "cpvPrefix");
        return prefix is null || CpvPrefixPattern().IsMatch(prefix)
            ? prefix
            : throw new McpException("cpvPrefix must be 2 to 8 digits, for example 72.");
    }

    public static void CheckDeadlineRange(DateOnly? deadlineFrom, DateOnly? deadlineTo)
    {
        if (deadlineTo < deadlineFrom)
        {
            throw new McpException("deadlineTo must not be before deadlineFrom.");
        }
    }

    /// <returns>The trimmed text, or <see langword="null"/> when the parameter was not given.</returns>
    private static string? Trimmed(string? value, string parameter)
    {
        var text = value?.Trim();
        return text?.Length == 0
            ? throw new McpException($"{parameter} must not be empty; leave it out if it is not needed.")
            : text;
    }

    private static string? Query(string? value, string parameter, int maxLength)
    {
        var text = Trimmed(value, parameter);
        return text is null || text.Length <= maxLength
            ? text
            : throw new McpException($"{parameter} must have 1 to {maxLength} characters.");
    }

    public static string? PublicationNumber(string? value, string parameter)
    {
        var number = Trimmed(value, parameter);
        return number is null || PublicationNumberPattern().IsMatch(number)
            ? number
            : throw new McpException($"{parameter} must be 1 to 6 digits, a hyphen and 4 digits, for example 123456-2026.");
    }

    public static DateOnly? Date(string? value, string parameter)
    {
        var text = Trimmed(value, parameter);
        if (text is null)
        {
            return null;
        }

        return DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new McpException($"{parameter} must be a date as {DateFormat}, for example 2026-12-01.");
    }

    private static void CheckLimit(int limit, int max)
    {
        if (limit < 1 || limit > max)
        {
            throw new McpException($"{nameof(limit)} must be between 1 and {max}.");
        }
    }

    // [0-9] and not \d: only ASCII digits count.
    [GeneratedRegex("^[0-9]{2,8}$")]
    private static partial Regex CpvPrefixPattern();

    [GeneratedRegex("^[0-9]{1,6}-[0-9]{4}$")]
    private static partial Regex PublicationNumberPattern();

    [GeneratedRegex("^PL[0-9A-Z]{1,3}$")]
    private static partial Regex NutsRegionPattern();
}
