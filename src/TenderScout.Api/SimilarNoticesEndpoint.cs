using System.Globalization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Embeddings;
using TenderScout.Infrastructure.Persistence;
using TenderScout.Infrastructure.Tools;

namespace TenderScout.Api;

internal static class SimilarNoticesEndpoint
{
    public static async Task<IResult> HandleAsync(
        string publicationNumber,
        string? limit,
        string? variant,
        string? publishedFrom,
        string? publishedTo,
        string? deadlineFrom,
        string? deadlineTo,
        string? region,
        NoticeEmbeddingRepository notices,
        IOptions<EmbeddingOptions> options,
        CancellationToken cancellationToken)
    {
        string number;
        try
        {
            number = TenderTools.PublicationNumber(publicationNumber, nameof(publicationNumber))
                ?? throw new McpException("publicationNumber is required.");
        }
        catch (McpException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(publicationNumber)] = [exception.Message] });
        }

        var count = NoticeEmbeddingRepository.DefaultSimilarLimit;
        if (limit is not null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out count)
            || count is < 1 or > NoticeEmbeddingRepository.MaxSimilarResults))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(limit)] = [$"limit must be a whole number from 1 to {NoticeEmbeddingRepository.MaxSimilarResults}."],
            });
        }

        SimilarNoticeFilters filters;
        try
        {
            filters = TenderTools.SimilarityFilters(variant, publishedFrom, publishedTo, deadlineFrom, deadlineTo, region);
        }
        catch (McpException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["filters"] = [exception.Message] });
        }

        var result = await notices.FindSimilarAsync(number, options.Value.Model, count, cancellationToken, filters).ConfigureAwait(false);
        return result switch
        {
            null => Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No notice with publication number {number} is stored."),
            { Ready: false } => Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "The notice has no usable embedding for the selected variant and model."),
            _ => Results.Ok(result.Notices),
        };
    }
}
