using System.Globalization;
using System.Text.Json;

namespace Metagraph.Reports;

public static class Validation
{
    private static readonly HashSet<string> ManagedParameters =
        new(["revision", "elementType", "groupByFields", "aggregates", "orderBy", "skip", "take"],
            StringComparer.OrdinalIgnoreCase);

    public static void Check(ReportDefinition? report, TemplateCatalog templates)
    {
        if (report is null)
            throw new ReportException("Передайте определение отчёта.");

        RequireText(report.Name, "Имя определения", 120);
        RequireText(report.Title, "Заголовок отчёта", 240);
        if (report.Author?.Length > 120)
            throw new ReportException("Имя автора должно содержать не более 120 символов.");

        templates.Get(report.TemplateId);
        Check(report.Source);
        ParseRevision(report.Revision);

        if (report.Columns is not { Count: >= 1 and <= 16 })
            throw new ReportException("Выберите от 1 до 16 колонок.");
        if (report.OrderBy is not { Count: <= 8 } || report.GroupBy is not { Count: <= 5 }
            || report.Aggregates is not { Count: <= 12 })
            throw new ReportException("Допустимо до 8 сортировок, 5 полей группировки и 12 агрегатов.");

        foreach (var column in report.Columns)
        {
            RequireText(column?.Field, "Поле колонки", 180);
            RequireText(column?.Header, "Заголовок колонки", 100);
        }

        foreach (var sort in report.OrderBy)
            RequireText(sort?.Field, "Поле сортировки", 180);

        foreach (var field in report.GroupBy)
            RequireText(field, "Поле группировки", 180);

        foreach (var aggregate in report.Aggregates)
        {
            RequireText(aggregate?.Label, "Название агрегата", 100);
            if (aggregate!.Function != AggregateFunction.Count || aggregate.Field is not null)
                RequireText(aggregate.Field, "Поле агрегата", 180);
        }

        RequireUnique(report.Columns.Select(c => c.Field), "Поле колонки");
        RequireUnique(report.OrderBy.Select(s => s.Field), "Поле сортировки");
        RequireUnique(report.GroupBy, "Поле группировки");
        RequireUnique(report.Aggregates.Select(a => a.Label), "Название агрегата");
    }

    public static void Check(ReportSource? source)
    {
        if (source is null)
            throw new ReportException("Выберите источник данных.");
        if (source.Kind == SourceKind.Structured)
            RequireText(source.ElementType, "Тип элемента", 120);
        if (source.Kind == SourceKind.Subgraph)
        {
            RequireText(source.ElementId, "Идентификатор элемента", 120);
            var id = source.ElementId!;
            if (id is "." or ".." || id.Any(char.IsControl) ||
                id.IndexOfAny(['/', '\\', '?', '%']) >= 0)
                throw new ReportException("Используйте идентификатор элемента, например Atom#500.");
            if (source.MaxDepth is < 1 or > 10)
                throw new ReportException("Глубина подграфа должна быть от 1 до 10.");
        }

        if (source.Parameters is not { } parameters) return;
        if (source.Kind == SourceKind.Subgraph)
            throw new ReportException("Настройте подграф с помощью идентификатора, глубины и флагов обхода.");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ReportException("Параметры запроса должны быть JSON-объектом.");
        if (parameters.GetRawText().Length > 32_000)
            throw new ReportException("Параметры запроса превышают допустимый объём.");
        RequireUnique(parameters.EnumerateObject().Select(p => p.Name), "Имя параметра", StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters.EnumerateObject())
        {
            if (ManagedParameters.Contains(parameter.Name))
                throw new ReportException($"Параметр «{parameter.Name}» задаётся в настройках отчёта.");
        }
    }

    public static ulong? ParseRevision(string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision)) return null;
        if (ulong.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return value;
        throw new ReportException("Ревизия должна быть целым числом от 0 до 18446744073709551615.");
    }

    private static void RequireText(string? value, string name, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum)
            throw new ReportException($"«{name}» должно содержать от 1 до {maximum} символов.");
    }

    private static void RequireUnique(IEnumerable<string> values, string name, StringComparer? comparer = null)
    {
        if (values.GroupBy(value => value, comparer ?? StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new ReportException($"«{name}» должно быть уникальным.");
    }
}
