using Microsoft.AspNetCore.Http.HttpResults;

namespace Metagraph.Reports;

public static class ReportEndpoints
{
    public static void MapReports(this WebApplication app)
    {
        var reports = app.MapGroup("/api/reports").WithTags("Reports")
            .ProducesProblem(400).ProducesProblem(500);
        reports.MapGet("/templates", (TemplateCatalog catalog) => TypedResults.Ok(catalog.All))
            .WithName("ListTemplates");
        reports.MapGet("/definitions", async (ReportStore store, CancellationToken token) =>
            TypedResults.Ok(await store.ListAsync(token))).WithName("ListDefinitions");
        reports.MapGet("/definitions/{id:guid}", async (Guid id, ReportStore store, CancellationToken token) =>
            TypedResults.Ok(await store.FindAsync(id, token) ?? throw ReportStore.MissingDefinition()))
            .WithName("GetDefinition").ProducesProblem(404);
        reports.MapPost("/definitions", async (ReportDefinition definition, TemplateCatalog catalog,
            ReportStore store, CancellationToken token) =>
        {
            Validation.Check(definition, catalog);
            var result = await store.SaveAsync(definition, null, token);
            return TypedResults.Created($"/api/reports/definitions/{result.Id}", result);
        }).WithName("CreateDefinition");
        reports.MapPut("/definitions/{id:guid}", async (Guid id, ReportDefinition definition, TemplateCatalog catalog,
            ReportStore store, CancellationToken token) =>
        {
            Validation.Check(definition, catalog);
            return TypedResults.Ok(await store.SaveAsync(definition, id, token));
        }).WithName("UpdateDefinition").ProducesProblem(404);
        reports.MapPost("/fields", async (FieldRequest request, ReportPipeline pipeline, CancellationToken token) =>
        {
            Validation.Check(request.Source);
            var revision = Validation.ParseRevision(request.Revision);
            return TypedResults.Ok(await pipeline.DiscoverAsync(request.Source, revision, token));
        }).WithName("DiscoverFields").WithStorageProblems();

        reports.MapPost("/preview", async (ReportRun request, TemplateCatalog catalog, ReportStore store,
            ReportPipeline pipeline, CancellationToken token) =>
        {
            var (definition, revision) = await ResolveAsync(request, catalog, store, token);
            return TypedResults.Ok(await pipeline.PreviewAsync(definition, revision, token));
        }).WithName("PreviewReport").WithStorageProblems();

        reports.MapPost("/export/{format}", async (string format, ReportRun request, TemplateCatalog catalog,
            ReportStore store, ReportPipeline pipeline, CancellationToken token) =>
        {
            var selected = ParseFormat(format);
            var (definition, revision) = await ResolveAsync(request, catalog, store, token);
            return AsDownload(await pipeline.ExportAsync(definition, revision, selected, background: false, token));
        }).WithName("ExportReport").WithStorageProblems().WithReportFile();

        reports.MapPost("/jobs/{format}", async (string format, ReportRun request, TemplateCatalog catalog,
            ReportStore store, BackgroundReports background, CancellationToken token) =>
        {
            var selected = ParseFormat(format);
            var (definition, revision) = await ResolveAsync(request, catalog, store, token);
            var job = background.Enqueue(definition, revision, selected);
            return TypedResults.Accepted($"/api/reports/jobs/{job.Id}", job);
        }).WithName("QueueReport").ProducesProblem(404);
        reports.MapGet("/jobs/{id}", async (string id, BackgroundReports background, CancellationToken token) =>
            TypedResults.Ok(await background.StatusAsync(id, token)))
            .WithName("GetReportJob").ProducesProblem(404);
        reports.MapGet("/jobs/{id}/file", async (string id, BackgroundReports background, CancellationToken token) =>
            AsDownload(await background.DownloadAsync(id, token)))
            .WithName("DownloadReportJob").ProducesProblem(404).ProducesProblem(409).WithReportFile();
    }

    private static async Task<(ReportDefinition Definition, ulong? Revision)> ResolveAsync(ReportRun request,
        TemplateCatalog catalog, ReportStore store, CancellationToken token)
    {
        if ((request.Definition is null) == (request.DefinitionId is null))
            throw new ReportException("Передайте определение отчёта или его сохранённый идентификатор.");
        if (request.UseHead && !string.IsNullOrWhiteSpace(request.Revision))
            throw new ReportException("Укажите либо текущую ревизию, либо её номер.");
        var definition = request.Definition ?? (await store.FindAsync(request.DefinitionId!.Value, token)
            ?? throw ReportStore.MissingDefinition()).Definition;
        Validation.Check(definition, catalog);
        var revision = request.UseHead ? null : Validation.ParseRevision(request.Revision ?? definition.Revision);
        return (definition, revision);
    }

    private static ReportFormat ParseFormat(string format) => format.ToLowerInvariant() switch
    {
        "html" => ReportFormat.Html,
        "pdf" => ReportFormat.Pdf,
        "csv" => ReportFormat.Csv,
        _ => throw new ReportException("Поддерживаемые форматы: HTML, PDF и CSV.")
    };

    private static FileContentHttpResult AsDownload(ReportFile file) => TypedResults.File(file.Content,
        file.ContentType, file.FileName);

    private static RouteHandlerBuilder WithStorageProblems(this RouteHandlerBuilder route) =>
        route.ProducesProblem(404).ProducesProblem(422).ProducesProblem(502).ProducesProblem(504);

    private static RouteHandlerBuilder WithReportFile(this RouteHandlerBuilder route) =>
        route.Produces<byte[]>(200, "text/html", "application/pdf", "text/csv");
}
