using System.Text;
using System.Text.Json;
using Metagraph.Reports;
using QuestPDF.Infrastructure;
using Xunit;

namespace Metagraph.Reports.Tests;

public sealed class ReportModelTests
{
    private static readonly TemplateCatalog Templates = new();
    private static readonly DateTimeOffset Generated = new(2026, 12, 10, 12, 30, 0, TimeSpan.FromHours(3));

    [Fact]
    public void BuildGroupsSortsProjectsAndCalculatesAllAggregates()
    {
        var definition = Templates.Get("status-summary").Definition with
        {
            GeneratedAt = Generated,
            Columns = [new("title", "Задача"), new("status", "Состояние"), new("hours", "Часы")],
            Aggregates =
            [
                new(AggregateFunction.Count, null, "Строк"),
                new(AggregateFunction.Count, "hours", "Оценено"),
                new(AggregateFunction.Sum, "hours", "Сумма"),
                new(AggregateFunction.Min, "hours", "Минимум"),
                new(AggregateFunction.Max, "hours", "Максимум"),
                new(AggregateFunction.Avg, "hours", "Среднее")
            ]
        };
        DataRow[] rows =
        [
            Row(new { title = "B", status = "Готова", hours = 2m }),
            Row(new { title = "A", status = "В работе", hours = 10m }),
            Row(new { title = "D", status = "Готова", hours = (decimal?)null }),
            Row(new { title = "C", status = "Готова", hours = 6m })
        ];

        var model = Build(definition, rows);

        Assert.Equal(Generated, model.GeneratedAt);
        Assert.Equal("6", model.Revision);
        Assert.Equal(4, model.RowCount);
        Assert.Equal(["Задача", "Состояние", "Часы"], model.Headers);
        Assert.Equal(["Состояние = В работе", "Состояние = Готова"], model.Groups.Select(group => group.Label));
        Assert.Equal(["C", "B", "D"], model.Groups[1].Rows.Select(row => row.Cells[0]));
        Assert.Equal(["3", "2", "8", "2", "6", "4"], model.Groups[1].Aggregates);
        Assert.Equal(["4", "3", "18", "2", "10", "6"], model.Totals);
    }

    [Fact]
    public void GroupsByMultipleFieldsWithoutMergingDistinctKeys()
    {
        var definition = Templates.Get("task-register").Definition with { GroupBy = ["status", "priority"], OrderBy = [] };
        var model = Build(definition,
            Row(new { status = "Готова", priority = "Средний" }),
            Row(new { status = "Готова", priority = "Высокий" }),
            Row(new { status = "Готова", priority = "Средний" }));

        Assert.Equal([2, 1], model.Groups.Select(group => group.Rows.Count));
        Assert.Equal("Статус = Готова · priority = Средний", model.Groups[0].Label);
    }

    [Fact]
    public void EmptyModelKeepsHeadersAndZeroCount()
    {
        var model = Build(Templates.Get("status-summary").Definition);

        Assert.Empty(model.Groups);
        Assert.Equal(["0", ""], model.Totals);
        Assert.NotEmpty(model.Headers);
        Assert.Contains(ReportModel.EmptyMessage, Html(model));
    }

    [Fact]
    public void InvalidNumericAggregateReturnsAnActionableError()
    {
        var definition = Templates.Get("status-summary").Definition;
        var error = Assert.Throws<ReportException>(() => Build(definition, Row(new { hours = "восемь" })));
        Assert.Equal(422, error.StatusCode);
        Assert.Contains("hours", error.Message);
    }

    [Fact]
    public void HtmlEscapesAllDocumentContentAndShowsGroupSummaries()
    {
        var definition = Templates.Get("status-summary").Definition with { Title = "<script>unsafe</script>", Author = "Иван & Анна" };
        var html = Html(Build(definition, Row(new { title = "<img>", status = "Готова", hours = 3 })));

        Assert.Contains("&lt;script&gt;unsafe&lt;/script&gt;", html);
        Assert.Contains("Иван &amp; Анна", html);
        Assert.Contains("&lt;img&gt;", html);
        Assert.Contains("Всего часов: 3", html);
        Assert.Contains("Подытог", html);
        Assert.DoesNotContain("<script>", html);
    }

    [Fact]
    public void CsvEscapesSeparatorsAndPotentialFormulas()
    {
        var definition = Templates.Get("status-summary").Definition;
        var model = Build(definition, Row(new { title = "Задача, \"А\"", assignee = "=FORMULA()", status = "Готова", hours = -5 }));
        var file = new CsvReportRenderer().Render(model);
        var csv = Encoding.UTF8.GetString(file.Content);

        Assert.StartsWith("\uFEFFТип строки,Группа,Задача", csv);
        Assert.Contains("\"Задача, \"\"А\"\"\",'=FORMULA(),-5", csv);
        Assert.Contains("Подытог", csv);
        Assert.Contains("Итого", csv);
    }

    [Fact]
    public void PdfContainsAPaginatedDocument()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var definition = Templates.Get("element-card").Definition;
        var model = Build(definition, Row(new { title = "Запуск Q4", type = "Project", id = "Atom#500", _depth = 0 }));
        var file = new PdfReportRenderer().Render(model);

        Assert.Equal("application/pdf", file.ContentType);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(file.Content[..5]));
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(file.Content));
    }

    private static ReportModel Build(ReportDefinition definition, params DataRow[] rows) =>
        new ReportModelBuilder(Templates, TimeProvider.System).Build(definition, new(rows, 6));

    private static DataRow Row<T>(T value) => new(JsonSerializer.SerializeToElement(value)
        .EnumerateObject().ToDictionary(property => property.Name, property => property.Value));

    private static string Html(ReportModel model) => Encoding.UTF8.GetString(new HtmlReportRenderer().Render(model).Content);
}
