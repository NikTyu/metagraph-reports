using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Metagraph.Reports;

public static class ReportJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}

public sealed record JobArtifact(ReportFile? File, string? Error);

public sealed class ReportStore
{
    private readonly string _connection;
    private readonly TimeProvider _clock;

    public ReportStore(IConfiguration configuration, IWebHostEnvironment environment, TimeProvider clock)
    {
        _clock = clock;
        var path = Path.GetFullPath(configuration["Reports:Database"] ?? "data/reports.db", environment.ContentRootPath);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS definitions (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, title TEXT NOT NULL, template_id TEXT NOT NULL,
                definition TEXT NOT NULL, updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS job_artifacts (
                id TEXT PRIMARY KEY, content BLOB, media_type TEXT, file_name TEXT, error TEXT, expires_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_job_artifacts_expiration ON job_artifacts(expires_at);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await DeleteExpiredAsync(db, cancellationToken);
    }

    public async Task<IReadOnlyList<DefinitionSummary>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT id, name, title, template_id, updated_at FROM definitions ORDER BY updated_at DESC, id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<DefinitionSummary>();
        while (await reader.ReadAsync(cancellationToken))
            list.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetDateTimeOffset(4)));
        return list;
    }

    public async Task<StoredDefinition?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT definition, updated_at FROM definitions WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        var definition = JsonSerializer.Deserialize<ReportDefinition>(reader.GetString(0), ReportJson.Options)!;
        return new(id, definition, reader.GetDateTimeOffset(1));
    }

    public async Task<StoredDefinition> SaveAsync(ReportDefinition definition, Guid? id, CancellationToken cancellationToken)
    {
        var written = new StoredDefinition(id ?? Guid.NewGuid(), definition, _clock.GetUtcNow());
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = id is null
            ? """
              INSERT INTO definitions(id, name, title, template_id, definition, updated_at)
              VALUES ($id, $name, $title, $template, $definition, $updated)
              """
            : """
              UPDATE definitions SET name = $name, title = $title, template_id = $template,
                 definition = $definition, updated_at = $updated WHERE id = $id
              """;
        command.Parameters.AddWithValue("$id", written.Id);
        command.Parameters.AddWithValue("$name", definition.Name);
        command.Parameters.AddWithValue("$title", definition.Title);
        command.Parameters.AddWithValue("$template", definition.TemplateId);
        command.Parameters.AddWithValue("$definition", JsonSerializer.Serialize(definition, ReportJson.Options));
        command.Parameters.AddWithValue("$updated", written.UpdatedAt);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw MissingDefinition();
        return written;
    }

    public async Task<JobArtifact?> FindArtifactAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT content, media_type, file_name, error FROM job_artifacts WHERE id = $id AND expires_at > $now
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeSeconds());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return reader.IsDBNull(3)
            ? new(new((byte[])reader.GetValue(0), reader.GetString(1), reader.GetString(2)), null)
            : new(null, reader.GetString(3));
    }

    public async Task SaveArtifactAsync(string id, JobArtifact artifact, CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO job_artifacts(id, content, media_type, file_name, error, expires_at)
            VALUES ($id, $content, $type, $name, $error, $expires)
            ON CONFLICT(id) DO UPDATE SET content = excluded.content, media_type = excluded.media_type,
                file_name = excluded.file_name, error = excluded.error, expires_at = excluded.expires_at
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$content", (object?)artifact.File?.Content ?? DBNull.Value);
        command.Parameters.AddWithValue("$type", (object?)artifact.File?.ContentType ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)artifact.File?.FileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)artifact.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$expires", _clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
        await DeleteExpiredAsync(db, cancellationToken);
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'definitions'";
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public static ReportException MissingDefinition() => new("Сохранённое определение не найдено.", 404);

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var db = new SqliteConnection(_connection);
        try
        {
            await db.OpenAsync(cancellationToken);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private async Task DeleteExpiredAsync(SqliteConnection db, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM job_artifacts WHERE expires_at <= $now";
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeSeconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
