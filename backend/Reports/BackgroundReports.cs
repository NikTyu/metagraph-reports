using System.Text.Json;
using Hangfire;
using Hangfire.Server;
using Hangfire.States;

namespace Metagraph.Reports;

public sealed class BackgroundReports(IBackgroundJobClient jobs, JobStorage storage, ReportStore store)
{
    public BackgroundStatus Enqueue(ReportDefinition definition, ulong? revision, ReportFormat format)
    {
        var payload = JsonSerializer.Serialize(definition, ReportJson.Options);
        var id = jobs.Enqueue<ReportJob>(job => job.GenerateAsync(payload, revision, format, null!, CancellationToken.None));
        return new(id, "queued");
    }

    public async Task<BackgroundStatus> StatusAsync(string id, CancellationToken token)
    {
        var state = State(id);
        if (state == SucceededState.StateName)
        {
            var artifact = await store.FindArtifactAsync(id, token);
            if (artifact?.File is not null) return new(id, "ready", $"/api/reports/jobs/{id}/file");
            return new(id, "failed", Error: artifact?.Error ?? "Срок хранения файла истёк.");
        }

        if (state == ProcessingState.StateName)
            return new(id, "processing");
        if (state == FailedState.StateName || state == DeletedState.StateName)
            return new(id, "failed", Error: "Не удалось сформировать отчёт. Повторите запуск или обратитесь к администратору.");
        return new(id, "queued");
    }

    public async Task<ReportFile> DownloadAsync(string id, CancellationToken token)
    {
        if (State(id) != SucceededState.StateName)
            throw new ReportException("Файл ещё не готов или формирование завершилось ошибкой.", 409);

        var artifact = await store.FindArtifactAsync(id, token);
        return artifact?.File ?? throw new ReportException(artifact?.Error ?? "Срок хранения файла истёк.", 404);
    }

    private string? State(string id)
    {
        if (id.Length > 80 || id.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw MissingJob();

        using var connection = storage.GetConnection();
        var data = connection.GetJobData(id);
        if (data?.Job?.Type != typeof(ReportJob)) throw MissingJob();
        return data.State;
    }

    private static ReportException MissingJob() => new("Фоновая задача не найдена или срок её хранения истёк.", 404);
}

public sealed class ReportJob(ReportPipeline pipeline, ReportStore store, ILogger<ReportJob> logger)
{
    [AutomaticRetry(Attempts = 2)]
    public async Task GenerateAsync(string payload, ulong? revision, ReportFormat format, PerformContext context,
        CancellationToken token)
    {
        var id = context.BackgroundJob.Id;
        var definition = JsonSerializer.Deserialize<ReportDefinition>(payload, ReportJson.Options)!;
        ReportFile file;
        try
        {
            file = await pipeline.ExportAsync(definition, revision, format, background: true, token);
        }
        catch (ReportException exception)
        {
            await store.SaveArtifactAsync(id, new(null, exception.Message), token);
            return;
        }

        await store.SaveArtifactAsync(id, new(file, null), token);
        logger.LogInformation("Saved {Format} artifact for report job {JobId}", format, id);
    }
}
