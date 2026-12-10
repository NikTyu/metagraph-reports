using System.Text.Json;

namespace Metagraph.Reports;

public enum SourceKind { Structured, Slice, Subgraph }
public enum ReportFormat { Html, Pdf, Csv }
public enum AggregateFunction { Count, Sum, Min, Max, Avg }
public enum SortDirection { Asc, Desc }

public sealed record ReportSource(
    SourceKind Kind,
    string? ElementType = null,
    JsonElement? Parameters = null,
    string? ElementId = null,
    int MaxDepth = 2,
    bool FollowContainment = true,
    bool FollowEdges = true);

public sealed record ReportColumn(string Field, string Header);
public sealed record ReportSort(string Field, SortDirection Direction = SortDirection.Asc);
public sealed record ReportAggregate(AggregateFunction Function, string? Field, string Label);

public sealed record ReportDefinition(
    string Name,
    string Title,
    string? Author,
    DateTimeOffset? GeneratedAt,
    string TemplateId,
    ReportSource Source,
    IReadOnlyList<ReportColumn> Columns,
    IReadOnlyList<ReportSort> OrderBy,
    IReadOnlyList<string> GroupBy,
    IReadOnlyList<ReportAggregate> Aggregates,
    string? Revision = null);

public sealed record ReportRun(ReportDefinition? Definition, Guid? DefinitionId = null, string? Revision = null,
    bool UseHead = false);
public sealed record FieldRequest(ReportSource Source, string? Revision = null);

public sealed record StoredDefinition(Guid Id, ReportDefinition Definition, DateTimeOffset UpdatedAt);
public sealed record DefinitionSummary(Guid Id, string Name, string Title, string TemplateId, DateTimeOffset UpdatedAt);
public sealed record FieldSample(string Field, string Example);
public sealed record FieldResult(IReadOnlyList<FieldSample> Fields, string Revision);
public sealed record PreviewResult(string Html, int RowCount, bool Truncated, string Revision, DateTimeOffset GeneratedAt);
public sealed record BackgroundStatus(string Id, string Status, string? FileUrl = null, string? Error = null);
public sealed record ReportFile(byte[] Content, string ContentType, string FileName);
public sealed record ReportTemplate(string Id, string Name, string Description, string Style, ReportDefinition Definition);

public sealed class ReportException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
