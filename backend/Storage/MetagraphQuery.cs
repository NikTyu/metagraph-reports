using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Metagraph.Reports;

public interface IMetagraphQuery
{
    Task<QueryResult> ReadAsync(ReportSource source, ulong? revision, int limit, CancellationToken cancellationToken);
}

public sealed class MetagraphQuery(HttpClient http, ILogger<MetagraphQuery> logger) : IMetagraphQuery
{
    private static readonly string[] StructuredCollections = ["rows", "items", "results", "elements"];
    private static readonly string[] SliceCollections = ["keys", "keyIds", "matches", "items", "results", "rows"];

    public async Task<QueryResult> ReadAsync(ReportSource source, ulong? revision, int limit,
        CancellationToken cancellationToken)
    {
        var pinnedRevision = revision ?? await ReadHeadAsync(cancellationToken);
        var rows = source.Kind switch
        {
            SourceKind.Structured => await ReadStructuredAsync(source, pinnedRevision, limit, cancellationToken),
            SourceKind.Slice => await ReadSliceAsync(source, pinnedRevision, limit, cancellationToken),
            SourceKind.Subgraph => await ReadSubgraphAsync(source, pinnedRevision, limit, cancellationToken),
            _ => throw new ReportException("Неизвестный источник данных.")
        };
        return new(rows.Take(limit).ToArray(), pinnedRevision, rows.Count > limit);
    }

    private async Task<ulong> ReadHeadAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/revisions/head");
        var root = await SendAsync(request, cancellationToken);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("revision", out var revision) &&
            (revision.ValueKind is JsonValueKind.Number or JsonValueKind.String) &&
            ulong.TryParse(Cell.Display(revision), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return value;
        throw InvalidResponse(request, "в ответе отсутствует корректная ревизия");
    }

    private async Task<List<DataRow>> ReadStructuredAsync(ReportSource source, ulong revision, int limit,
        CancellationToken cancellationToken)
    {
        var payload = Parameters(source);
        payload["elementType"] = source.ElementType;
        payload["revision"] = revision;
        var rows = new List<DataRow>();

        while (rows.Count <= limit)
        {
            var take = Math.Min(100, limit + 1 - rows.Count);
            payload["skip"] = rows.Count;
            payload["take"] = take;
            using var request = JsonPost("api/v1/query/structured", payload);
            var root = await SendAsync(request, cancellationToken);
            var batch = Collection(root, StructuredCollections, request);
            if (batch.GetArrayLength() == 0) break;

            foreach (var item in batch.EnumerateArray().Take(limit + 1 - rows.Count))
                rows.Add(Normalize(item, request));
        }

        return rows;
    }

    private async Task<List<DataRow>> ReadSliceAsync(ReportSource source, ulong revision, int limit,
        CancellationToken cancellationToken)
    {
        var parameters = Parameters(source);
        parameters["revision"] = revision;
        using var request = JsonPost("api/v1/multidimensional/slice", parameters);
        var root = await SendAsync(request, cancellationToken);
        return Collection(root, SliceCollections, request).EnumerateArray().Take(limit + 1)
            .Select(item => Normalize(item, request, slice: true)).ToList();
    }

    private async Task<List<DataRow>> ReadSubgraphAsync(ReportSource source, ulong revision, int limit,
        CancellationToken cancellationToken)
    {
        var id = Uri.EscapeDataString(source.ElementId!);
        var path = FormattableString.Invariant(
            $"api/v1/elements/{id}/subgraph?revision={revision}&maxDepth={source.MaxDepth}&followContainment={source.FollowContainment.ToString().ToLowerInvariant()}&followEdges={source.FollowEdges.ToString().ToLowerInvariant()}");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var root = await SendAsync(request, cancellationToken);
        var elements = Collection(root, ["elements"], request);
        var rows = elements.EnumerateArray().Select(item => Normalize(item, request)).ToArray();
        var byId = new Dictionary<string, DataRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (Cell.IsEmpty(row.Value("id")) || !byId.TryAdd(Cell.Display(row.Value("id")), row))
                throw InvalidResponse(request, "у элемента подграфа отсутствует уникальный идентификатор");
        }

        var rootId = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("rootId", out var found)
            ? Cell.Display(found) : source.ElementId!;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<DataRow>();
        void Visit(string elementId, int depth)
        {
            if (ordered.Count > limit || depth > source.MaxDepth ||
                !byId.TryGetValue(elementId, out var row) || !visited.Add(elementId))
                return;
            var fields = new Dictionary<string, JsonElement>(row.Fields) { ["_depth"] = JsonSerializer.SerializeToElement(depth) };
            ordered.Add(new(fields, depth));
            var children = row.Value("children");
            if (source.FollowContainment && children.ValueKind == JsonValueKind.Array)
                foreach (var child in children.EnumerateArray())
                    Visit(Cell.Display(child), depth + 1);
        }

        Visit(rootId, 0);
        ordered.AddRange(rows.Where(row => !visited.Contains(Cell.Display(row.Value("id"))))
            .Take(Math.Max(0, limit + 1 - ordered.Count)));
        return ordered;
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Metagraph returned {StatusCode} for {Method} {Path}", (int)response.StatusCode,
                    request.Method, request.RequestUri?.OriginalString.Split('?')[0]);
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                        new ReportException("Хранилище отклонило параметры запроса или ревизию.", 422),
                    HttpStatusCode.NotFound =>
                        new ReportException("Хранилище не нашло указанный элемент, ревизию или маршрут.", 404),
                    _ => new ReportException("Центральное хранилище временно недоступно.", 502)
                };
            }

            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }
        catch (JsonException)
        {
            throw InvalidResponse(request, "ответ не является корректным JSON");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Metagraph request timeout for {Method}", request.Method);
            throw new ReportException("Центральное хранилище не ответило вовремя.", 504);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("Metagraph request failed with {Failure} for {Method}", exception.HttpRequestError, request.Method);
            throw new ReportException("Не удалось получить данные из центрального хранилища. Проверьте подключение и доступность сервиса.", 502);
        }
    }

    private JsonElement Collection(JsonElement root, string[] names, HttpRequestMessage request)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
                if (root.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array)
                    return items;
        }
        throw InvalidResponse(request, $"ожидался массив {string.Join(" / ", names)}");
    }

    private DataRow Normalize(JsonElement item, HttpRequestMessage request, bool slice = false)
    {
        if (slice && item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            return new(new Dictionary<string, JsonElement> { ["keyId"] = item });
        if (item.ValueKind != JsonValueKind.Object)
            throw InvalidResponse(request, "строка результата не является объектом");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && property.Name is "attributes" or "fields")
            {
                foreach (var attribute in property.Value.EnumerateObject())
                    fields.TryAdd(attribute.Name, Unwrap(attribute.Value));
            }
        }
        foreach (var property in item.EnumerateObject())
        {
            if (property.Name is not ("attributes" or "fields") || property.Value.ValueKind != JsonValueKind.Object)
                fields[property.Name] = Unwrap(property.Value);
        }
        if (slice && !fields.ContainsKey("keyId") && fields.TryGetValue("id", out var id))
            fields.Add("keyId", id);
        return new(fields);
    }

    private static JsonElement Unwrap(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("dataType", out _) &&
        value.TryGetProperty("value", out var literal) ? literal : value;

    private ReportException InvalidResponse(HttpRequestMessage request, string detail)
    {
        logger.LogWarning("Unsupported Metagraph response from {Method} {Path}: {Detail}", request.Method,
            request.RequestUri?.OriginalString.Split('?')[0], detail);
        return new("Получен неподдерживаемый ответ центрального хранилища. Проверьте версию его API.", 502);
    }

    private static JsonObject Parameters(ReportSource source) =>
        source.Parameters is { } parameters ? JsonNode.Parse(parameters.GetRawText())!.AsObject() : new();

    private static HttpRequestMessage JsonPost(string path, JsonObject payload) =>
        new(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
}
