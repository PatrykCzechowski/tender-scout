using Scalar.AspNetCore;
using TenderScout.Api;
using TenderScout.Domain.Notices;
using TenderScout.Infrastructure.Agent;
using TenderScout.Infrastructure.Answering;
using TenderScout.Infrastructure.Embeddings;
using TenderScout.Infrastructure.Persistence;
using TenderScout.Infrastructure.Tools;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<TenderScoutDbContext>("tenderscout", configureDbContextOptions: options => options.UsePgvector());

builder.AddBearerAuthentication(Scopes.NoticesRead, Scopes.DocumentsAsk);
builder.Services.AddProblemDetails();

// A body that is not JSON is the caller's mistake in every environment: 400, not an exception as in Development.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
builder.Services.AddOpenApi(options => options
    .AddDocumentTransformer<BearerSecurityScheme>()
    .AddOperationTransformer<BearerSecurityScheme>());
builder.Services.AddChunkEmbeddings();
builder.Services.AddQuestionAnswering();
builder.Services.AddScoped<NoticeQueries>();
builder.Services.AddSingleton<DocumentPreview>();
builder.Services.AddTenderAgent();

var app = builder.Build();

app.UseExceptionHandler();

// Gives an error response that has no body, such as that 400, problem details.
app.UseStatusCodePages();

// The web page: index.html and its files from wwwroot, served at "/". Unknown paths stay 404.
app.UseDefaultFiles();
app.UseStaticFiles();

// Everything above is public: the page's files are served before a token is looked at. Of the routes below,
// those that return data name the scope they require; an integration test fails when a new route has none.
app.UseAuthentication();
app.UseAuthorization();

app.MapDefaultEndpoints();
app.MapOpenApi();

// What the page needs to sign in: where the issuer is and which client the page is. Neither is a secret.
app.MapGet("/sign-in-settings", (IConfiguration configuration) => Results.Ok(new
{
    authority = configuration["Authentication:Schemes:Bearer:Authority"],
    clientId = configuration["WebSignIn:ClientId"],
})).ExcludeFromDescription();
if (app.Environment.IsDevelopment())
{
    app.MapScalarApiReference();
}

// The handler returns IResult, so the responses are declared here for the OpenAPI document.
app.MapPost("/ask", AskEndpoint.HandleAsync)
    .RequireAuthorization(Scopes.DocumentsAsk)
    .WithSummary("Answers a question from the stored tender documents.")
    .WithDescription("200 holds an answer with its citations, or a refusal with refused set to true and no citations.")
    .Produces<AskResponse>()
    .ProducesValidationProblem()
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

app.MapPost("/agent", AgentEndpoint.HandleAsync)
    .RequireAuthorization(Scopes.DocumentsAsk)
    .WithSummary("Answers a question that needs several searches, with a model that calls the notice and document tools.")
    .WithDescription("200 holds an answer with the notices and passages it rests on, or a refusal, and the tool calls that were made. limitReached is true when the search stopped at a limit.")
    .Produces<AgentResponse>()
    .ProducesValidationProblem()
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/notices", NoticesEndpoint.HandleAsync)
    .RequireAuthorization(Scopes.NoticesRead)
    .WithSummary("Lists stored notices, soonest submission deadline first.")
    .WithDescription(
        "The filters are those of the search_notices tool, plus hasDocuments. limit is 50 when not given and at most " +
        "200; total counts every matching notice, whatever the limit. Notices without a deadline come last.")
    .Produces<NoticeList>()
    .ProducesValidationProblem();

app.MapGet("/notices/{publicationNumber}/similar", SimilarNoticesEndpoint.HandleAsync)
    .RequireAuthorization(Scopes.NoticesRead)
    .WithSummary("Finds similar notices within the optional dates and place of performance.")
    .WithDescription("Uses stored title or title-description embeddings from the configured model. Excludes publications " +
        "of the source procedure and keeps one publication per known TED procedure. limit defaults to 5 and accepts values from 1 to 20.")
    .Produces<IReadOnlyList<SimilarNotice>>()
    .ProducesValidationProblem()
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict);

app.MapGet("/notices/{publicationNumber}/documents",
        (string publicationNumber, DocumentPreview preview, TenderScoutDbContext database, CancellationToken ct) =>
            preview.ListAsync(publicationNumber, database, ct))
    .RequireAuthorization(Scopes.DocumentsAsk)
    .WithSummary("Lists documents with a PDF available for preview.");

app.MapGet("/notices/{publicationNumber}/documents/{docId}/pdf",
        (string publicationNumber, string docId, DocumentPreview preview, TenderScoutDbContext database,
            HttpContext context, CancellationToken ct) => preview.OpenAsync(publicationNumber, docId, database, context, ct))
    .RequireAuthorization(Scopes.DocumentsAsk)
    .WithSummary("Opens a tender document as a PDF.")
    .Produces(StatusCodes.Status200OK, contentType: "application/pdf")
    .Produces(StatusCodes.Status404NotFound);

app.Run();
