using System.Text.Json;

namespace Metagraph.Demo;

public static class TaskTrackerStorage
{
    private const ulong Head = 6;
    private static readonly Dataset Data = JsonSerializer.Deserialize<Dataset>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "task-tracker.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static void Map(WebApplication app)
    {
        app.MapGet("/health", () => new { status = "Healthy", headRevision = Head, engine = "task-tracker-demo" });
        app.MapGet("/api/v1/revisions/head", () => new
        {
            revision = Head, committedAtUtc = "2026-12-10T09:00:00Z", author = "task-tracker-demo", comment = "Задача завершена"
        });
        app.MapPost("/api/v1/query/structured", Structured);
        app.MapPost("/api/v1/multidimensional/slice", Slice);
        app.MapGet("/api/v1/elements/{id}/subgraph", Subgraph);
    }

    private static IResult Structured(StructuredRequest request)
    {
        var revision = request.Revision ?? Head;
        if (!KnownRevision(revision) || request.Skip < 0 || request.Take is < 1 or > 100)
            return Results.BadRequest();
        if (request.Traversals is { Length: > 0 } ||
            (request.Filters?.Any(filter => filter.Operator is not ("eq" or "ne")) ?? false))
            return Results.UnprocessableEntity();

        var query = Elements(revision).Where(element => element.Type == request.ElementType);
        foreach (var filter in request.Filters ?? [])
            query = query.Where(element => Matches(element, filter));
        var elements = query.Skip(request.Skip).Take(request.Take).ToArray();
        if (request.SelectFields is not { Length: > 0 } projection)
            return Results.Ok(new { revision, rows = elements });

        var rows = elements.Select(element => projection.Distinct(StringComparer.Ordinal)
            .ToDictionary(field => field, field => GetField(element, field)));
        return Results.Ok(new { revision, rows });
    }

    private static IResult Slice(SliceRequest request)
    {
        var revision = request.Revision ?? Head;
        if (!KnownRevision(revision)) return Results.BadRequest();

        var keys = Data.Tasks.Where(task => (request.MustContainPairs ?? []).All(pair =>
            pair.Value.Value.ValueKind == JsonValueKind.String &&
            pair.Value.Value.GetString() == (pair.Axis switch
            {
                "Project" => Data.Projects.First(project => project.Id == task.ProjectId).Title,
                "Status" => StatusKey(Status(task, revision)),
                "Assignee" => Data.People.First(person => person.Id == task.AssigneeId).Name,
                _ => null
            }))).Select(task => new { task.KeyId, targetId = task.Id }).ToArray();
        return Results.Ok(new { revision, keys });
    }

    private static IResult Subgraph(string id, ulong? revision, int maxDepth = 2,
        bool followContainment = true, bool followEdges = true)
    {
        var selectedRevision = revision ?? Head;
        if (!KnownRevision(selectedRevision) || maxDepth is < 1 or > 10) return Results.BadRequest();
        var all = Elements(selectedRevision).ToDictionary(element => element.Id, StringComparer.Ordinal);
        if (!all.ContainsKey(id)) return Results.NotFound();
        var selected = new Dictionary<string, Element>(StringComparer.Ordinal);
        var queue = new Queue<(string Id, int Depth)>();
        queue.Enqueue((id, 0));
        while (queue.TryDequeue(out var next))
        {
            var element = all[next.Id];
            if (!selected.TryAdd(element.Id, element) || next.Depth >= maxDepth) continue;
            if (followContainment)
                foreach (var child in element.Children) queue.Enqueue((child, next.Depth + 1));
            if (followEdges)
                foreach (var link in element.Links) queue.Enqueue((link.ToId, next.Depth + 1));
        }
        var links = selected.Values.SelectMany(element => element.Links)
            .Where(link => followEdges && selected.ContainsKey(link.ToId));
        return Results.Ok(new { rootId = id, revision = selectedRevision, elements = selected.Values, links });
    }

    private static IEnumerable<Element> Elements(ulong revision)
    {
        foreach (var project in Data.Projects)
            yield return new(project.Id, "Atom", "Project", 5,
                new() { ["title"] = new("string", project.Title), ["description"] = new("string", project.Description) },
                Data.Tasks.Where(task => task.ProjectId == project.Id).Select(task => task.Id).ToArray(), []);
        foreach (var task in Data.Tasks)
        {
            var project = Data.Projects.First(project => project.Id == task.ProjectId);
            var person = Data.People.First(person => person.Id == task.AssigneeId);
            yield return new(task.Id, "Atom", "Task", task.StatusAt5 is null ? 5 : revision,
                new()
                {
                    ["title"] = new("string", task.Title), ["project"] = new("string", project.Title),
                    ["assignee"] = new("string", person.Name), ["status"] = new("string", Status(task, revision)),
                    ["hours"] = new("decimal", task.Hours), ["priority"] = new("string", task.Priority),
                    ["dueDate"] = new("date", task.DueDate), ["projectId"] = new("gepRef", project.Id)
                }, [], [new("AssignedTo", task.Id, person.Id, null, null, true, 5)]);
        }
        foreach (var person in Data.People)
            yield return new(person.Id, "Atom", "Person", 5, new() { ["title"] = new("string", person.Name) }, [], []);
    }

    private static object? GetField(Element element, string field) => field switch
    {
        "id" => element.Id, "kind" => element.Kind, "type" => element.Type, "revision" => element.Revision,
        "children" => element.Children, "links" => element.Links,
        _ => element.Attributes.GetValueOrDefault(field)
    };

    private static bool Matches(Element element, Filter filter)
    {
        var actual = GetField(element, filter.Field);
        if (actual is Literal literal) actual = literal.Value;
        var expected = filter.Value;
        if (expected.ValueKind == JsonValueKind.Object && expected.TryGetProperty("value", out var unwrapped))
            expected = unwrapped;
        var equal = expected.ValueKind != JsonValueKind.Undefined &&
            JsonElement.DeepEquals(JsonSerializer.SerializeToElement(actual), expected);
        return filter.Operator == "eq" ? equal : !equal;
    }

    private static bool KnownRevision(ulong revision) => revision is 5 or Head;
    private static string Status(TrackerTask task, ulong revision) => revision == 5 ? task.StatusAt5 ?? task.Status : task.Status;
    private static string StatusKey(string status) => status switch
    {
        "В работе" => "Active", "Готова" => "Done", _ => "Todo"
    };

    private sealed record Project(string Id, string Title, string Description);
    private sealed record Person(string Id, string Name);
    private sealed record TrackerTask(string Id, string KeyId, string ProjectId, string AssigneeId, string Title,
        string? StatusAt5, string Status, string Priority, decimal Hours, string DueDate);
    private sealed record Dataset(Project[] Projects, Person[] People, TrackerTask[] Tasks);
    private sealed record Literal(string DataType, object Value);
    private sealed record Element(string Id, string Kind, string Type, ulong Revision,
        Dictionary<string, Literal> Attributes, string[] Children, Link[] Links);
    private sealed record Link(string Kind, string FromId, string ToId, string? SourcePort, string? TargetPort,
        bool Active, ulong Revision);
    private sealed record Filter(string Field, string Operator, JsonElement Value);
    private sealed record StructuredRequest(string ElementType, ulong? Revision, Filter[]? Filters,
        JsonElement[]? Traversals, string[]? SelectFields, int Skip = 0, int Take = 100);
    private sealed record AxisPair(string Axis, AxisValue Value);
    private sealed record AxisValue(string DataType, JsonElement Value);
    private sealed record SliceRequest(ulong? Revision, AxisPair[]? MustContainPairs);
}
