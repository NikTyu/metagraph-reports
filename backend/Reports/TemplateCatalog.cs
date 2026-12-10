using System.Text.Json;

namespace Metagraph.Reports;

public sealed class TemplateCatalog
{
    public IReadOnlyList<ReportTemplate> All { get; } =
    [
        new("task-register", "Реестр задач", "Таблица задач с исполнителями и трудозатратами.", "table",
            new("Реестр задач", "Реестр задач проекта", "", null, "task-register", new(SourceKind.Structured, "Task"),
                [new("title", "Задача"), new("project", "Проект"), new("assignee", "Исполнитель"),
                 new("status", "Статус"), new("hours", "Часы")],
                [new("title")], [], [])),
        new("status-summary", "Сводка по статусам", "Группы по статусам, количество задач и сумма часов.", "summary",
            new("Сводка по статусам", "Сводка по статусам", "", null, "status-summary", new(SourceKind.Structured, "Task"),
                [new("title", "Задача"), new("assignee", "Исполнитель"), new("hours", "Часы")],
                [new("status"), new("hours", SortDirection.Desc)], ["status"],
                [new(AggregateFunction.Count, null, "Задач"), new(AggregateFunction.Sum, "hours", "Всего часов")])),
        new("element-card", "Карточка проекта", "Состав подграфа с уровнями вложенности.", "card",
            new("Карточка проекта", "Карточка проекта «Запуск Q4»", "", null, "element-card",
                new(SourceKind.Subgraph, ElementId: "Atom#500", FollowEdges: false),
                [new("title", "Элемент"), new("type", "Тип"), new("id", "Идентификатор"),
                 new("_depth", "Уровень"), new("children", "Вложенные элементы")], [], [], [])),
        new("slice-register", "Многомерный срез", "Ключи по координатам проекта и статуса.", "slice",
            new("Многомерный срез", "Активные задачи проекта", "", null, "slice-register",
                new(SourceKind.Slice, Parameters: JsonSerializer.SerializeToElement(new
                {
                    mustContainPairs = new[]
                    {
                        new { axis = "Project", value = new { dataType = "string", value = "Запуск Q4" } },
                        new { axis = "Status", value = new { dataType = "string", value = "Active" } }
                    }
                })),
                [new("keyId", "Ключ"), new("targetId", "Элемент")], [new("keyId")], [], []))
    ];

    public ReportTemplate Get(string? id) => All.FirstOrDefault(template => template.Id == id)
        ?? throw new ReportException("Выберите один из доступных шаблонов.");
}
