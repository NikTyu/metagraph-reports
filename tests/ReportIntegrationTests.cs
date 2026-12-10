using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Metagraph.Demo;
using Metagraph.Reports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metagraph.Reports.Tests;

public sealed class DemoFixture : IAsyncLifetime
{
    private WebApplication _storage = null!;
    private WebApplicationFactory<Program> _reports = null!;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"reports-tests-{Guid.NewGuid():N}");
    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _storage = builder.Build();
        TaskTrackerStorage.Map(_storage);
        await _storage.StartAsync();

        _reports = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("Metagraph:BaseUrl", _storage.Urls.Single());
            host.UseSetting("Reports:Database", Path.Combine(_directory, "reports.db"));
            host.ConfigureLogging(logging => logging.ClearProviders());
        });
        Client = _reports.CreateClient();
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        await _reports.DisposeAsync();
        await _storage.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}

public sealed class ReportIntegrationTests(DemoFixture fixture) : IClassFixture<DemoFixture>
{
    private const string Api = "/api/reports";
    private static readonly TemplateCatalog Templates = new();
    private HttpClient Client => fixture.Client;

    [Fact]
    public async Task HealthAndOpenApiAreAvailable()
    {
        var health = await Client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        var openApi = await Client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        Assert.StartsWith("3.1.", openApi.GetProperty("openapi").GetString());
        var paths = openApi.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/health", out _));
        Assert.True(paths.TryGetProperty(Api + "/preview", out _));
        Assert.True(paths.TryGetProperty(Api + "/jobs/{id}/file", out _));
        var templates = await Client.GetFromJsonAsync<ReportTemplate[]>(Api + "/templates", ReportJson.Options);
        Assert.InRange(templates!.Length, 3, 5);
    }

    [Theory]
    [InlineData("html", "text/html", "<!doctype html>")]
    [InlineData("csv", "text/csv", "Задача,Проект,Исполнитель,Статус,Часы")]
    [InlineData("pdf", "application/pdf", "%PDF-")]
    public async Task StructuredSourceGeneratesDownload(string format, string mediaType, string marker)
    {
        var definition = Templates.Get("task-register").Definition;
        using var response = await Post($"/export/{format}", new ReportRun(definition));
        response.EnsureSuccessStatusCode();
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.EndsWith("." + format, response.Content.Headers.ContentDisposition?.FileName);
        Assert.Contains(marker, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SliceUsesRevisionAndTypedCoordinates()
    {
        var definition = Templates.Get("slice-register").Definition;
        var old = await Preview(new ReportRun(definition, Revision: "5"));
        var latest = await Preview(new ReportRun(definition));
        Assert.Equal("5", old.Revision);
        Assert.Equal("6", latest.Revision);
        Assert.Equal(latest.RowCount + 1, old.RowCount);
        Assert.Contains("Key#901", old.Html);
        Assert.DoesNotContain("Key#901", latest.Html);
    }

    [Fact]
    public async Task SubgraphVisitsChildrenAndCanFollowEdges()
    {
        var definition = Templates.Get("element-card").Definition;
        var containment = await Preview(new ReportRun(definition, Revision: "5"));
        var withEdges = await Preview(new ReportRun(definition with { Source = definition.Source with { FollowEdges = true } }));
        Assert.Equal(7, containment.RowCount);
        Assert.Equal(10, withEdges.RowCount);
        Assert.Contains("Atom#500", containment.Html);
        Assert.Contains("Atom#101", containment.Html);
        Assert.Contains("style=\"--depth:1\"", containment.Html);
        Assert.Contains("Анна Смирнова", withEdges.Html);
    }

    [Fact]
    public async Task SavedReportCanBeUpdatedAndRunOnHistoricalOrCurrentData()
    {
        var template = Templates.Get("task-register").Definition;
        var parameters = JsonSerializer.SerializeToElement(new
        {
            filters = new[] { new { field = "id", @operator = "eq", value = "Atom#101" } },
            selectFields = new[] { "title", "status" }
        });
        var definition = template with { Revision = "5", Source = template.Source with { Parameters = parameters } };
        using var created = await Post("/definitions", definition);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var record = (await created.Content.ReadFromJsonAsync<StoredDefinition>(ReportJson.Options))!;
        var stored = await Client.GetFromJsonAsync<StoredDefinition>(created.Headers.Location, ReportJson.Options);
        Assert.Equal(record.Id, stored!.Id);

        using var updated = await Client.PutAsJsonAsync($"{Api}/definitions/{record.Id}",
            definition with { Title = "История задачи" }, ReportJson.Options);
        updated.EnsureSuccessStatusCode();
        var summaries = await Client.GetFromJsonAsync<DefinitionSummary[]>(Api + "/definitions", ReportJson.Options);
        Assert.Contains(summaries!, item => item.Id == record.Id && item.Title == "История задачи");

        var historic = await Preview(new ReportRun(null, record.Id));
        var current = await Preview(new ReportRun(null, record.Id, UseHead: true));
        Assert.Equal("5", historic.Revision);
        Assert.Equal("6", current.Revision);
        Assert.Equal(1, historic.RowCount);
        Assert.Contains("История задачи", historic.Html);
        Assert.Contains("В работе", historic.Html);
        Assert.Contains("Готова", current.Html);

        using var fields = await Post("/fields", new FieldRequest(definition.Source, "5"));
        fields.EnsureSuccessStatusCode();
        var discovered = await fields.Content.ReadFromJsonAsync<FieldResult>(ReportJson.Options);
        Assert.Contains(discovered!.Fields, item => item.Field == "title" && item.Example == "Написать отчёт");
    }

    [Fact]
    public async Task BackgroundExportReturnsAReadyFile()
    {
        var definition = Templates.Get("status-summary").Definition;
        using var queued = await Post("/jobs/csv", new ReportRun(definition, Revision: "5"));
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        BackgroundStatus? status;
        do
        {
            status = await Client.GetFromJsonAsync<BackgroundStatus>(queued.Headers.Location, ReportJson.Options, timeout.Token);
            if (status?.Status is "ready" or "failed") break;
            await Task.Delay(150, timeout.Token);
        } while (true);

        Assert.Equal("ready", status!.Status);
        using var downloaded = await Client.GetAsync(status.FileUrl, timeout.Token);
        Assert.Equal("text/csv", downloaded.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Всего часов", await downloaded.Content.ReadAsStringAsync(timeout.Token));
    }

    [Fact]
    public async Task MissingDataAndInvalidRevisionHaveReadableFeedback()
    {
        var template = Templates.Get("task-register").Definition;
        var empty = await Preview(new ReportRun(template with { Source = template.Source with { ElementType = "UnknownType" } }));
        Assert.Equal(0, empty.RowCount);
        Assert.Contains(ReportModel.EmptyMessage, empty.Html);

        using var invalid = await Post("/preview", new ReportRun(template, Revision: "4"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Contains("ревизию", (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());

        using var malformed = await Post("/preview", new ReportRun(template with { Source = null! }));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    private async Task<PreviewResult> Preview(ReportRun request)
    {
        using var response = await Post("/preview", request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<PreviewResult>(body, ReportJson.Options)!;
    }

    private Task<HttpResponseMessage> Post<T>(string path, T body) =>
        Client.PostAsJsonAsync(Api + path, body, ReportJson.Options);
}
