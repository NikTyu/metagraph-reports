using System.Globalization;
using System.Text;
using CsvHelper;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Scriban;
using Scriban.Runtime;

namespace Metagraph.Reports;

public interface IReportRenderer
{
    ReportFormat Format { get; }
    ReportFile Render(ReportModel report);
}

public abstract class ReportRenderer(ReportFormat format, string mediaType) : IReportRenderer
{
    public ReportFormat Format { get; } = format;

    public ReportFile Render(ReportModel report) =>
        new(Write(report), mediaType, $"report-{report.GeneratedAt:yyyyMMdd-HHmmss}.{Format.ToString().ToLowerInvariant()}");

    protected abstract byte[] Write(ReportModel report);
}

public sealed class ReportRendererFactory(IEnumerable<IReportRenderer> renderers)
{
    private readonly Dictionary<ReportFormat, IReportRenderer> _renderers = renderers.ToDictionary(renderer => renderer.Format);

    public IReportRenderer Get(ReportFormat format) => _renderers.TryGetValue(format, out var renderer)
        ? renderer : throw new ReportException("Поддерживаемые форматы: HTML, PDF и CSV.");
}

public sealed class HtmlReportRenderer() : ReportRenderer(ReportFormat.Html, "text/html; charset=utf-8")
{
    private static readonly Template Document = Load();

    protected override byte[] Write(ReportModel report)
    {
        var globals = new ScriptObject
        {
            ["report"] = report,
            ["empty_message"] = ReportModel.EmptyMessage
        };
        var context = new TemplateContext { LoopLimit = 0 };
        context.PushGlobal(globals);
        return Encoding.UTF8.GetBytes(Document.Render(context));
    }

    private static Template Load()
    {
        using var stream = typeof(HtmlReportRenderer).Assembly.GetManifestResourceStream("Metagraph.Reports.Templates.report.scriban")
            ?? throw new InvalidOperationException("The embedded report template is missing.");
        using var reader = new StreamReader(stream);
        var template = Template.Parse(reader.ReadToEnd());
        if (template.HasErrors)
            throw new InvalidOperationException(string.Join(Environment.NewLine, template.Messages));
        return template;
    }
}

public sealed class CsvReportRenderer() : ReportRenderer(ReportFormat.Csv, "text/csv; charset=utf-8")
{
    protected override byte[] Write(ReportModel report)
    {
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);
        var grouped = report.Groups.Any(group => group.Label is not null);
        var annotated = grouped || report.AggregateLabels.Count > 0;
        if (annotated)
        {
            csv.WriteField("Тип строки");
            csv.WriteField("Группа");
        }
        foreach (var header in report.Headers.Concat(report.AggregateLabels)) csv.WriteField(Safe(header));
        csv.NextRecord();

        foreach (var group in report.Groups)
        {
            foreach (var row in group.Rows)
                WriteRecord("Данные", group.Label, row.Cells, []);
            if (group.Aggregates.Count > 0)
                WriteRecord("Подытог", group.Label, [], group.Aggregates);
        }
        if (report.Totals.Count > 0)
            WriteRecord("Итого", null, [], report.Totals);
        csv.Flush();
        writer.Flush();
        return output.ToArray();

        void WriteRecord(string type, string? group, IReadOnlyList<string> cells, IReadOnlyList<string> aggregates)
        {
            if (annotated)
            {
                csv.WriteField(type);
                csv.WriteField(Safe(group ?? ""));
            }
            for (var index = 0; index < report.Headers.Count; index++)
                csv.WriteField(index < cells.Count ? Safe(cells[index]) : "");
            for (var index = 0; index < report.AggregateLabels.Count; index++)
                csv.WriteField(index < aggregates.Count ? Safe(aggregates[index]) : "");
            csv.NextRecord();
        }
    }

    private static string Safe(string value)
    {
        var trimmed = value.TrimStart();
        if (value.Length > 0 && value[0] is '\t' or '\r' or '\n')
            return "'" + value;
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' &&
            !decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return "'" + value;
        return value;
    }
}

public sealed class PdfReportRenderer() : ReportRenderer(ReportFormat.Pdf, "application/pdf")
{
    protected override byte[] Write(ReportModel report)
    {
        var color = report.Style switch
        {
            "summary" => "#115E59",
            "card" => "#244574",
            "slice" => "#7C4510",
            _ => "#4338CA"
        };
        var document = Document.Create(document => document.Page(page =>
        {
            page.Size(report.Headers.Count > 5 ? PageSizes.A4.Landscape() : PageSizes.A4);
            page.Margin(34);
            page.DefaultTextStyle(style => style.FontFamily("Lato").FontSize(9).FontColor("#172135"));
            page.Header().PaddingBottom(16).Column(column =>
            {
                column.Spacing(5);
                column.Item().Text(report.Title).FontSize(22).Bold().FontColor(color);
                column.Item().Text($"Сформирован: {report.FormattedDate}  ·  Ревизия: {report.Revision}");
                if (!string.IsNullOrWhiteSpace(report.Author))
                    column.Item().Text($"Автор: {report.Author}");
            });
            page.Content().Column(column =>
            {
                column.Spacing(10);
                if (report.RowCount == 0) column.Item().Text(ReportModel.EmptyMessage);
                foreach (var group in report.Groups)
                {
                    if (group.Label is not null)
                        column.Item().PreventPageBreak().Text(group.Label).FontSize(12).Bold().FontColor(color);
                    if (group.Rows.Count > 0)
                        column.Item().Table(table => WriteTable(table, report, group, color));
                    if (group.Aggregates.Count > 0)
                        column.Item().Text($"Подытог: {FormatTotals(report.AggregateLabels, group.Aggregates)}");
                }
                if (report.Totals.Count > 0)
                    column.Item().PaddingTop(5).Text($"Итого: {FormatTotals(report.AggregateLabels, report.Totals)}").Bold();
            });
            page.Footer().AlignRight().Text(text =>
            {
                text.Span("Страница ");
                text.CurrentPageNumber();
                text.Span(" / ");
                text.TotalPages();
            });
        }));
        return document.GeneratePdf();
    }

    private static void WriteTable(TableDescriptor table, ReportModel report, ModelGroup group, string color)
    {
        table.ColumnsDefinition(columns =>
        {
            foreach (var header in report.Headers) columns.RelativeColumn();
        });
        table.Header(header =>
        {
            foreach (var title in report.Headers)
                header.Cell().Background(color).Padding(5).Text(title).FontColor(Colors.White).Bold();
        });
        foreach (var row in group.Rows)
        {
            for (var index = 0; index < row.Cells.Count; index++)
            {
                var cell = table.Cell().BorderBottom(0.5f).BorderColor("#E2E8F0").Padding(5);
                if (report.Style == "card" && index == 0 && row.Depth is > 0)
                    cell = cell.PaddingLeft(Math.Min(row.Depth.Value, 6) * 6);
                cell.Text(row.Cells[index].Replace("\0", ""));
            }
        }
    }

    private static string FormatTotals(IReadOnlyList<string> labels, IReadOnlyList<string> values) =>
        string.Join("  ·  ", labels.Zip(values, (label, value) => $"{label}: {(value.Length == 0 ? "—" : value)}"));
}
