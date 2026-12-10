using System.Text.Json;
using System.Text.Json.Serialization;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.PostgreSql;
using Metagraph.Reports;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using QuestPDF.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128 * 1024);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(
    new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(options =>
{
    options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "Metagraph Reports API";
        document.Info.Version = "1.0.0";
        return Task.CompletedTask;
    });
});

var upstream = configuration["Metagraph:BaseUrl"] ?? "http://localhost:5080/";
if (!Uri.TryCreate(upstream.TrimEnd('/') + "/", UriKind.Absolute, out var upstreamUri) ||
    upstreamUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(upstreamUri.Query) ||
    !string.IsNullOrEmpty(upstreamUri.Fragment))
    throw new InvalidOperationException("Metagraph:BaseUrl must be an absolute HTTP(S) base URL.");

builder.Services.AddHttpClient<IMetagraphQuery, MetagraphQuery>(client =>
{
    client.BaseAddress = upstreamUri;
    client.Timeout = TimeSpan.FromSeconds(30);
    client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
    if (configuration["Metagraph:Token"] is { Length: > 0 } token)
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TemplateCatalog>();
builder.Services.AddSingleton<ReportModelBuilder>();
builder.Services.AddSingleton<ReportStore>();
builder.Services.AddSingleton<ReportTelemetry>();
builder.Services.AddSingleton<IReportRenderer, HtmlReportRenderer>();
builder.Services.AddSingleton<IReportRenderer, CsvReportRenderer>();
builder.Services.AddSingleton<IReportRenderer, PdfReportRenderer>();
builder.Services.AddSingleton<ReportRendererFactory>();
builder.Services.AddTransient<ReportPipeline>();
builder.Services.AddTransient<BackgroundReports>();
builder.Services.AddTransient<ReportJob>();
builder.Services.AddHealthChecks().AddCheck<ReportsHealth>("report_storage");

var postgres = configuration.GetConnectionString("Hangfire");
builder.Services.AddHangfire(options =>
{
    options.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
        .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings();
    if (string.IsNullOrWhiteSpace(postgres)) options.UseInMemoryStorage();
    else options.UsePostgreSqlStorage(connection => connection.UseNpgsqlConnection(postgres));
});
builder.Services.AddHangfireServer(options => options.WorkerCount = 2);

var otlpEnabled = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
builder.Logging.AddOpenTelemetry(options =>
{
    options.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(ReportTelemetry.Name));
    options.IncludeFormattedMessage = true;
    options.IncludeScopes = true;
    if (otlpEnabled) options.AddOtlpExporter();
});
builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService(ReportTelemetry.Name))
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource(ReportTelemetry.Name);
        if (otlpEnabled) tracing.AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddMeter(ReportTelemetry.Name);
        if (otlpEnabled) metrics.AddOtlpExporter();
    });

if (!Enum.TryParse<LicenseType>(configuration["Reports:QuestPdfLicense"] ?? "Community", true, out var license) ||
    !Enum.IsDefined(license))
    throw new InvalidOperationException("Reports:QuestPdfLicense must be a QuestPDF license type.");
QuestPDF.Settings.License = license;

var app = builder.Build();
app.UseExceptionHandler(error => error.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var status = exception switch
    {
        ReportException report => report.StatusCode,
        BadHttpRequestException badRequest => badRequest.StatusCode,
        _ => 500
    };
    var detail = exception switch
    {
        ReportException report => report.Message,
        BadHttpRequestException => "Не удалось прочитать параметры запроса. Проверьте формат и размер данных.",
        _ => "Произошла ошибка при обработке отчёта."
    };
    await Results.Problem(statusCode: status, detail: detail).ExecuteAsync(context);
}));
app.UseStatusCodePages();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();
app.MapGet("/health", async (HealthCheckService checks, CancellationToken token) =>
{
    var health = await checks.CheckHealthAsync(token);
    return TypedResults.Json(new { status = health.Status.ToString() },
        statusCode: health.Status == HealthStatus.Healthy ? 200 : 503);
}).WithName("GetHealth").WithTags("System").Produces(503).AllowAnonymous();
app.MapReports();
await app.Services.GetRequiredService<ReportStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.RunAsync();

public partial class Program;

internal sealed class ReportsHealth(ReportStore store, JobStorage jobs) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!await store.IsReadyAsync(cancellationToken)) return HealthCheckResult.Unhealthy("Report database is unavailable.");
        using var connection = jobs.GetConnection();
        _ = connection.GetAllItemsFromSet("servers");
        return HealthCheckResult.Healthy();
    }
}
