using System.Text.Json;
using Taslim.PdfExtractionWorker;

if (args.Length == 2 && args[0] == "--pdf-parser-child")
{
    var options = PdfWorkerOptions.FromEnvironment();
    var result = PdfParser.ExtractFile(args[1], options.MaxExtractedTextCharacters);
    Console.Out.WriteLine(JsonSerializer.Serialize(result, PdfWorkerJson.Options));
    await Console.Out.FlushAsync();
    return 0;
}

var workerOptions = PdfWorkerOptions.FromEnvironment();
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = workerOptions.MaxInputBytes);
builder.Services.AddSingleton(workerOptions);
builder.Services.AddSingleton<PdfExtractionSupervisor>();
var app = builder.Build();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (PdfExtractionSupervisor supervisor) =>
{
    var memoryLimit = ContainerMemoryLimit.ReadFiniteLimitBytes();
    if (workerOptions.RequireFiniteContainerMemoryLimit && memoryLimit is null)
        return Results.Json(new { status = "not-ready", reason = "finite-container-memory-limit-required" }, PdfWorkerJson.Options, statusCode: StatusCodes.Status503ServiceUnavailable);

    return Results.Json(new
    {
        status = "ready",
        memoryLimitBytes = memoryLimit,
        maximumInputBytes = supervisor.MaximumInputBytes,
        timeoutMilliseconds = supervisor.TimeoutMilliseconds,
        maximumConcurrency = supervisor.MaximumConcurrency,
        timeoutAndConcurrencyAreUncalibratedCandidates =
            supervisor.TimeoutMilliseconds != PdfWorkerOptions.DefaultTimeoutMilliseconds
            || supervisor.MaximumConcurrency != PdfWorkerOptions.DefaultMaxConcurrency
            || memoryLimit != PdfWorkerOptions.StagedMemoryLimitBytes,
    }, PdfWorkerJson.Options);
});

app.MapPost("/v1/extract", async (HttpRequest request, PdfExtractionSupervisor supervisor, CancellationToken cancellationToken) =>
{
    var contentType = request.ContentType?.Split(';', 2)[0].Trim();
    if (!string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

    if (request.ContentLength is long contentLength && contentLength > workerOptions.MaxInputBytes)
        return Results.Json(PdfExtractionResult.Failed(), PdfWorkerJson.Options);

    var result = await supervisor.ExtractAsync(request.Body, cancellationToken);
    if (result.Status == PdfExtractionStatus.Busy)
    {
        request.HttpContext.Response.Headers.RetryAfter = "1";
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
    if (result.Status == PdfExtractionStatus.Ready)
        request.HttpContext.Response.Headers["X-Taslim-Pdf-Page-Format"] = "escaped-v1";
    return Results.Json(result, PdfWorkerJson.Options);
});

await app.RunAsync();
return 0;
