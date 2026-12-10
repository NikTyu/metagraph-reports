using System.Globalization;
using System.Text.Json;

namespace Metagraph.Reports;

public sealed record DataRow(IReadOnlyDictionary<string, JsonElement> Fields, int? Depth = null)
{
    public JsonElement Value(string field) => Fields.GetValueOrDefault(field);
}

public sealed record QueryResult(IReadOnlyList<DataRow> Rows, ulong Revision, bool Truncated = false);
public sealed record ModelRow(IReadOnlyList<string> Cells, int? Depth);
public sealed record ModelGroup(string? Label, IReadOnlyList<ModelRow> Rows, IReadOnlyList<string> Aggregates);
public sealed record ReportModel(
    string Title,
    string? Author,
    DateTimeOffset GeneratedAt,
    string Revision,
    string Style,
    IReadOnlyList<string> Headers,
    IReadOnlyList<string> AggregateLabels,
    IReadOnlyList<ModelGroup> Groups,
    IReadOnlyList<string> Totals,
    int RowCount,
    bool Truncated)
{
    public const string EmptyMessage = "По выбранным условиям данные не найдены.";
    public string FormattedDate => GeneratedAt.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture);
}

public static class Cell
{
    public static bool IsEmpty(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    public static string Display(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(Display)),
        _ => value.GetRawText()
    };

    public static string Key(JsonElement value)
    {
        if (IsEmpty(value)) return "null";
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number.ToString("G29", CultureInfo.InvariantCulture);
        return JsonSerializer.Serialize(value);
    }

    public static int Compare(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            if (left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b)) return a.CompareTo(b);
            return left.GetDouble().CompareTo(right.GetDouble());
        }
        if (left.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            right.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return left.GetBoolean().CompareTo(right.GetBoolean());
        if (left.ValueKind != right.ValueKind) return left.ValueKind.CompareTo(right.ValueKind);
        return StringComparer.Ordinal.Compare(Display(left), Display(right));
    }
}

public sealed class ReportModelBuilder(TemplateCatalog templates, TimeProvider time)
{
    public ReportModel Build(ReportDefinition definition, QueryResult query)
    {
        var ordered = definition.OrderBy.Count == 0 ? query.Rows :
            query.Rows.OrderBy(row => row, Comparer<DataRow>.Create((left, right) =>
                CompareRows(left, right, definition.OrderBy))).ToArray();

        var groups = definition.GroupBy.Count == 0
            ? [BuildGroup(null, ordered, definition, includeAggregates: false)]
            : ordered.GroupBy(row => JsonSerializer.Serialize(definition.GroupBy.Select(field => Cell.Key(row.Value(field)))))
                .Select(group => BuildGroup(GroupLabel(definition, group.First()), group, definition, includeAggregates: true))
                .ToArray();

        return new(definition.Title, definition.Author, definition.GeneratedAt ?? time.GetUtcNow(),
            query.Revision.ToString(CultureInfo.InvariantCulture), templates.Get(definition.TemplateId).Style,
            definition.Columns.Select(column => column.Header).ToArray(),
            definition.Aggregates.Select(aggregate => aggregate.Label).ToArray(), groups,
            definition.Aggregates.Select(aggregate => Aggregate(ordered, aggregate)).ToArray(),
            query.Rows.Count, query.Truncated);
    }

    private static int CompareRows(DataRow left, DataRow right, IReadOnlyList<ReportSort> rules)
    {
        foreach (var rule in rules)
        {
            var a = left.Value(rule.Field);
            var b = right.Value(rule.Field);
            if (Cell.IsEmpty(a))
            {
                if (Cell.IsEmpty(b)) continue;
                return 1;
            }
            if (Cell.IsEmpty(b)) return -1;
            var comparison = Cell.Compare(a, b);
            if (comparison != 0) return rule.Direction == SortDirection.Desc ? -comparison : comparison;
        }
        return 0;
    }

    private static string GroupLabel(ReportDefinition definition, DataRow row) =>
        string.Join(" · ", definition.GroupBy.Select(field =>
        {
            var header = definition.Columns.FirstOrDefault(column => column.Field == field)?.Header ?? field;
            var value = row.Value(field);
            return $"{header} = {(Cell.IsEmpty(value) ? "—" : Cell.Display(value))}";
        }));

    private static ModelGroup BuildGroup(string? label, IEnumerable<DataRow> rows, ReportDefinition definition,
        bool includeAggregates)
    {
        var cells = rows.Select(row => new ModelRow(
            definition.Columns.Select(column => Cell.Display(row.Value(column.Field))).ToArray(), row.Depth)).ToArray();
        return new(label, cells, includeAggregates
            ? definition.Aggregates.Select(aggregate => Aggregate(rows, aggregate)).ToArray() : []);
    }

    private static string Aggregate(IEnumerable<DataRow> rows, ReportAggregate aggregate)
    {
        if (aggregate.Field is null) return rows.Count().ToString(CultureInfo.InvariantCulture);
        var values = rows.Select(row => row.Value(aggregate.Field)).Where(value => !Cell.IsEmpty(value)).ToArray();
        if (aggregate.Function == AggregateFunction.Count) return values.Length.ToString(CultureInfo.InvariantCulture);
        if (values.Length == 0) return "";

        if (aggregate.Function is AggregateFunction.Min or AggregateFunction.Max)
        {
            var extreme = values[0];
            foreach (var value in values.Skip(1))
            {
                var comparison = Cell.Compare(value, extreme);
                if (aggregate.Function == AggregateFunction.Min ? comparison < 0 : comparison > 0) extreme = value;
            }
            return Cell.Display(extreme);
        }

        try
        {
            var numbers = values.Select(value => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
                ? number : throw new ReportException($"Для агрегата «{aggregate.Label}» нужны числовые значения поля «{aggregate.Field}».", 422));
            var result = aggregate.Function == AggregateFunction.Sum ? numbers.Sum() : numbers.Average();
            return result.ToString("G29", CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            throw new ReportException($"Результат агрегата «{aggregate.Label}» превышает поддерживаемый диапазон.", 422);
        }
    }
}
