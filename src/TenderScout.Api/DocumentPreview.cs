using Microsoft.EntityFrameworkCore;
using TenderScout.Infrastructure.Persistence;

namespace TenderScout.Api;

internal sealed class DocumentPreview(IConfiguration configuration)
{
    private readonly string? _folder = configuration["DocumentImport:DocumentsFolder"];

    public async Task<PreviewDocument[]> ListAsync(
        string publicationNumber, TenderScoutDbContext database, CancellationToken cancellationToken)
    {
        var documents = await database.Documents.AsNoTracking()
            .Where(document => document.PublicationNumber == publicationNumber)
            .OrderBy(document => document.DocId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return [.. documents.Where(document => FindPdf(document) is not null)
            .Select(document => new PreviewDocument(document.DocId, IsDemo(document)))];
    }

    public async Task<IResult> OpenAsync(
        string publicationNumber, string docId, TenderScoutDbContext database,
        HttpContext context, CancellationToken cancellationToken)
    {
        var document = await database.Documents.AsNoTracking()
            .SingleOrDefaultAsync(document => document.PublicationNumber == publicationNumber && document.DocId == docId,
                cancellationToken).ConfigureAwait(false);
        var path = document is null ? null : FindPdf(document);
        if (path is null)
        {
            return Results.NotFound();
        }

        FileStream stream;
        try
        {
            stream = File.OpenRead(path);
        }
        catch (IOException)
        {
            return Results.NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.NotFound();
        }

        try
        {
            var header = new byte[1024];
            var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            if (header.AsSpan(0, read).IndexOf("%PDF-"u8) < 0)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return Results.NotFound();
            }

            stream.Position = 0;
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(stream, "application/pdf", enableRangeProcessing: true);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private string? FindPdf(DocumentEntity document)
    {
        var relative = IsDemo(document) ? Path.Combine("demo", document.DocId + ".pdf") : document.Path;
        if (string.IsNullOrWhiteSpace(_folder) || Path.IsPathRooted(relative)
            || !string.Equals(Path.GetExtension(relative), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var root = Path.GetFullPath(_folder);
        try
        {
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(segment => segment is "." or ".."))
            {
                return null;
            }

            var path = root;
            foreach (var segment in segments)
            {
                path = Path.Combine(path, segment);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    return null;
                }
            }

            return File.Exists(path) ? path : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // DemoData stores a placeholder path and hash. Its PDFs are explicitly labelled reproductions.
    private static bool IsDemo(DocumentEntity document) =>
        document.Path == "a.pdf" && document.Sha256 == new string('a', 64)
        && document.DocId.StartsWith("syn-", StringComparison.Ordinal);
}

internal sealed record PreviewDocument(string DocId, bool Demo);
