using DocIntel.Api.Ai;
using DocIntel.Api.Auth;
using DocIntel.Api.Data;
using DocIntel.Api.Documents;
using DocIntel.Api.Ingestion;
using DocIntel.Api.Questions;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
// In Development minimal APIs throw on malformed requests instead of answering 400; keep their status code
// rather than letting the exception handler turn a client error into a 500.
builder.Services.Configure<ExceptionHandlerOptions>(o =>
    o.StatusCodeSelector = ex => ex is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(
    builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Connection string 'Postgres' is not configured."),
    npgsql => npgsql.UseVector()));

builder.Services.AddAppAuthentication(builder.Configuration);
builder.Services.AddAppAi(builder.Configuration);
builder.Services.AddIngestion(builder.Configuration);
builder.Services.AddQuestionAnswering(builder.Configuration);

// Reject oversized uploads before they are buffered; 64 KB covers multipart headers and boundaries.
var maxUploadBytes = builder.Configuration.GetValue<long?>("Ingestion:MaxFileSizeBytes") ?? IngestionOptions.DefaultMaxFileSizeBytes;
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = maxUploadBytes + 64 * 1024);

var app = builder.Build();

// Auto-migration is a local/test convenience only. In production run migrations as a separate deployment step
// (dotnet ef migrations bundle), so several app instances never race to migrate the same database.
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapAuthEndpoints(app.Environment);
app.MapDocumentEndpoints();
app.MapQuestionEndpoints();

app.Run();

// Exposes the entry point to WebApplicationFactory in the integration tests.
public partial class Program;
