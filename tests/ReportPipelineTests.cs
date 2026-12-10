using System.Text;
using System.Text.Json;
using Metagraph.Reports;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Metagraph.Reports.Tests;

public sealed class ReportPipelineTests
{
    [Fact]
    public async Task LargeQueryShowsSampleAndRequiresBackgroundForCompleteExport()
    {
        var templates = new TemplateCatalog();
        var definition = templates.Get("task-register").Definition with
        {
            Columns = [new("id", "Идентификатор")],
            OrderBy = [new("id")]
        };
        using var telemetry = new ReportTelemetry();
        var pipeline = new ReportPipeline(new LargeQuery(), new(templates, TimeProvider.System),
            new([new HtmlReportRenderer(), new CsvReportRenderer()]), telemetry, NullLogger<ReportPipeline>.Instance);

        var preview = await pipeline.PreviewAsync(definition, 6, default);
        Assert.True(preview.Truncated);
        Assert.Equal(ReportPipeline.PreviewRows, preview.RowCount);
        Assert.Contains("Предпросмотр первых 100 записей", preview.Html);

        var error = await Assert.ThrowsAsync<ReportException>(() =>
            pipeline.ExportAsync(definition, 6, ReportFormat.Csv, background: false, default));
        Assert.Equal(422, error.StatusCode);
        Assert.Contains("фоновое", error.Message);

        var exported = await pipeline.ExportAsync(definition, 6, ReportFormat.Csv, background: true, default);
        var csv = Encoding.UTF8.GetString(exported.Content);
        Assert.Equal(601, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.EndsWith("600\r\n", csv);
    }

    private sealed class LargeQuery : IMetagraphQuery
    {
        public Task<QueryResult> ReadAsync(ReportSource source, ulong? revision, int limit, CancellationToken cancellationToken)
        {
            const int count = 600;
            var rows = Enumerable.Range(1, Math.Min(count, limit)).Select(index =>
                new DataRow(new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(index) }))
                .ToArray();
            return Task.FromResult(new QueryResult(rows, revision ?? 6, count > limit));
        }
    }
}
