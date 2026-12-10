using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Metagraph.Reports;

public sealed class ReportTelemetry : IDisposable
{
    public const string Name = "Metagraph.Reports";
    public ActivitySource Activities { get; } = new(Name);
    private readonly Meter _meter = new(Name);
    public Counter<long> Executions { get; }
    public Histogram<double> Duration { get; }

    public ReportTelemetry()
    {
        Executions = _meter.CreateCounter<long>("reports.executions");
        Duration = _meter.CreateHistogram<double>("reports.duration", "ms");
    }

    public void Dispose()
    {
        Activities.Dispose();
        _meter.Dispose();
    }
}

public sealed class ReportPipeline(IMetagraphQuery query, ReportModelBuilder builder, ReportRendererFactory renderers,
    ReportTelemetry telemetry, ILogger<ReportPipeline> logger)
{
    public const int PreviewRows = 100;
    public const int SyncRows = 500;
    public const int BackgroundRows = 10_000;

    public async Task<PreviewResult> PreviewAsync(ReportDefinition definition, ulong? revision, CancellationToken token)
    {
        var (model, file) = await ExecuteAsync(definition, revision, ReportFormat.Html, "preview", PreviewRows, token);
        return new(System.Text.Encoding.UTF8.GetString(file.Content), model.RowCount, model.Truncated,
            model.Revision, model.GeneratedAt);
    }

    public async Task<ReportFile> ExportAsync(ReportDefinition definition, ulong? revision, ReportFormat format,
        bool background, CancellationToken token)
    {
        var (_, file) = await ExecuteAsync(definition, revision, format, background ? "background" : "sync",
            background ? BackgroundRows : SyncRows, token);
        return file;
    }

    public async Task<FieldResult> DiscoverAsync(ReportSource source, ulong? revision, CancellationToken token)
    {
        var sample = await query.ReadAsync(source, revision, 30, token);
        var fields = sample.Rows.SelectMany(row => row.Fields)
            .GroupBy(field => field.Key, StringComparer.Ordinal).OrderBy(field => field.Key, StringComparer.Ordinal)
            .Select(field =>
            {
                var value = Cell.Display(field.FirstOrDefault(pair => !Cell.IsEmpty(pair.Value)).Value);
                if (value.Length > 90) value = value[..90] + "…";
                return new FieldSample(field.Key, value);
            }).Take(200).ToArray();
        return new(fields, sample.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task<(ReportModel Model, ReportFile File)> ExecuteAsync(ReportDefinition definition, ulong? revision,
        ReportFormat format, string mode, int limit, CancellationToken token)
    {
        using var activity = telemetry.Activities.StartActivity("report.generate");
        activity?.SetTag("report.source", definition.Source.Kind.ToString());
        activity?.SetTag("report.mode", mode);
        activity?.SetTag("report.format", format.ToString());
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        logger.LogInformation("Starting {Mode} report from {Source} as {Format}", mode, definition.Source.Kind, format);
        try
        {
            QueryResult data;
            using (telemetry.Activities.StartActivity("report.query"))
                data = await query.ReadAsync(definition.Source, revision, limit, token);
            if (data.Truncated && mode != "preview")
                throw new ReportException(mode == "sync"
                    ? $"Отчёт содержит больше {SyncRows} строк. Запустите фоновое формирование."
                    : $"Отчёт превышает предел {BackgroundRows} строк. Уточните условия запроса.", 422);

            token.ThrowIfCancellationRequested();
            ReportModel model;
            using (telemetry.Activities.StartActivity("report.build"))
                model = builder.Build(definition, data);
            ReportFile file;
            using (telemetry.Activities.StartActivity("report.render"))
                file = renderers.Get(format).Render(model);

            outcome = "success";
            activity?.SetTag("report.rows", model.RowCount);
            logger.LogInformation("Generated {Format} report at revision {Revision}: {Rows} rows, {Bytes} bytes",
                format, model.Revision, model.RowCount, file.Content.Length);
            return (model, file);
        }
        catch (ReportException exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            logger.LogWarning("Report {Mode} stopped with status {StatusCode}: {Reason}", mode, exception.StatusCode, exception.Message);
            throw;
        }
        finally
        {
            var tags = new TagList { { "mode", mode }, { "format", format.ToString() }, { "outcome", outcome } };
            telemetry.Executions.Add(1, tags);
            telemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
        }
    }
}
