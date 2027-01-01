using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using TenderScout.Domain.Notices;

namespace TenderScout.Infrastructure.Ted;

/// <summary>
/// Maps TED notices to <see cref="Notice"/>. Optional fields fall back to <see langword="null"/> (or empty);
/// only a missing publication number or publication date is treated as a broken response.
/// </summary>
internal static partial class TedNoticeMapper
{
    /// <summary>Languages tried in order for multilingual fields before falling back to any available one.</summary>
    private static readonly string[] PreferredLanguages = ["pol", "eng"];

    internal static Notice Map(TedNoticeDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.PublicationNumber))
        {
            throw new TedApiException("TED returned a notice without a publication number.");
        }

        var publicationDate = ParseDate(dto.PublicationDate)
            ?? throw new TedApiException(
                $"TED notice {dto.PublicationNumber} has a missing or invalid publication date '{dto.PublicationDate}'.");

        var cpvCodes = (dto.CpvCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new Notice(
            PublicationNumber: dto.PublicationNumber.Trim(),
            Title: NullIfBlank(PickLanguage(dto.Title)),
            BuyerName: NullIfBlank(PickLanguage(dto.BuyerName)?.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))),
            MainCpvCode: NullIfBlank(dto.MainCpvCode?.FirstOrDefault(code => !string.IsNullOrWhiteSpace(code))),
            CpvCodes: cpvCodes,
            PublicationDate: publicationDate,
            SubmissionDeadline: dto.TenderDeadlines?.Select(ParseDate).Where(date => date is not null).Min(),
            Link: ParseLink(dto.Links))
        {
            ProcedureId = Guid.TryParseExact(dto.ProcedureId?.Trim(), "D", out var procedureId) && procedureId != Guid.Empty
                ? procedureId
                : null,
            SearchMetadata = new NoticeSearchMetadata(
                ShortDescription(PickLanguage(dto.Description)),
                PerformanceRegions(dto.PlaceOfPerformance)),
        };
    }

    /// <summary>
    /// TED dates come as <c>yyyy-MM-dd</c> followed by a UTC offset, e.g. <c>2026-10-20+02:00</c>;
    /// the calendar date is what matters, so the offset is ignored.
    /// </summary>
    private static DateOnly? ParseDate(string? value) =>
        value is { Length: >= 10 }
        && DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static Uri? ParseLink(Dictionary<string, Dictionary<string, string>>? links)
    {
        var html = links?.GetValueOrDefault("html");
        return Uri.TryCreate(PickLanguage(html), UriKind.Absolute, out var uri) ? uri : null;
    }

    private static T? PickLanguage<T>(Dictionary<string, T>? values)
        where T : class
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        foreach (var language in PreferredLanguages)
        {
            foreach (var (key, value) in values)
            {
                if (string.Equals(key, language, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }
        }

        return values.Values.FirstOrDefault();
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal const int MaxDescriptionLength = 650;

    internal static string? ShortDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var plain = Markup().Replace(WebUtility.HtmlDecode(value), " ");
        var text = string.Join(' ', plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxDescriptionLength)
        {
            var lastSpace = text.LastIndexOf(' ', MaxDescriptionLength);
            text = text[..(lastSpace > 0 ? lastSpace : MaxDescriptionLength)];
        }

        return NullIfBlank(text);
    }

    internal static string[] PerformanceRegions(IEnumerable<string>? values) =>
        [.. (values ?? []).Select(value => value.Trim().ToUpperInvariant())
            .Where(value => PolishNuts().IsMatch(value))
            .SelectMany(value => Enumerable.Range(3, value.Length - 2).Select(length => value[..length]))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    [GeneratedRegex(@"</?[a-zA-Z][^<>]*>")]
    private static partial Regex Markup();

    [GeneratedRegex("^PL[0-9A-Z]{1,3}$")]
    private static partial Regex PolishNuts();
}
