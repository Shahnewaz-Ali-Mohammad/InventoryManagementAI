using Dapper;
using InventoryManagement.Models;
using Microsoft.Data.SqlClient;

namespace InventoryManagement.Data;

// Persists every question the AI Assistant has answered, along
// with the SQL it generated for that question. This lets an
// exact repeat of a previous question reuse the already-known
// SQL instead of paying OpenAI to regenerate it from scratch.
// The query itself is always re-executed live against the
// database, so results are never stale even when the SQL comes
// from history.
public class AiQueryHistoryRepository
{
    private readonly string _connectionString;

    public AiQueryHistoryRepository(IConfiguration configuration)
    {
        _connectionString =
            configuration.GetConnectionString("InventoryDatabase")
            ?? throw new InvalidOperationException(
                "Connection string not found.");
    }

    private SqlConnection CreateConnection()
    {
        return new SqlConnection(_connectionString);
    }

    // Creates the history table on first run. The rest of this
    // app's non-Product tables (Sales, SaleItems, etc.) were also
    // created outside of EF Core migrations, so this follows the
    // same pattern instead of introducing a new one.
    public async Task EnsureTableExistsAsync()
    {
        const string sql = """
            IF NOT EXISTS (
                SELECT 1 FROM sys.tables WHERE name = 'AiQueryHistory'
            )
            BEGIN
                CREATE TABLE AiQueryHistory
                (
                    Id INT IDENTITY PRIMARY KEY,
                    NormalizedQuestion NVARCHAR(450) NOT NULL,
                    NormalizedIntent NVARCHAR(450) NULL,
                    Question NVARCHAR(MAX) NOT NULL,
                    RequiresDatabase BIT NOT NULL,
                    GeneratedSql NVARCHAR(MAX) NULL,
                    Answer NVARCHAR(MAX) NOT NULL,
                    HitCount INT NOT NULL DEFAULT 1,
                    CreatedAt DATETIME2 NOT NULL,
                    LastUsedAt DATETIME2 NOT NULL
                );

                CREATE INDEX IX_AiQueryHistory_NormalizedQuestion
                    ON AiQueryHistory (NormalizedQuestion);

                CREATE INDEX IX_AiQueryHistory_NormalizedIntent
                    ON AiQueryHistory (NormalizedIntent);
            END

            -- Older databases created before intent-based caching
            -- existed won't have this column yet. Add it in place
            -- rather than requiring the table to be dropped.
            IF NOT EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID('AiQueryHistory')
                  AND name = 'NormalizedIntent'
            )
            BEGIN
                ALTER TABLE AiQueryHistory
                    ADD NormalizedIntent NVARCHAR(450) NULL;

                CREATE INDEX IX_AiQueryHistory_NormalizedIntent
                    ON AiQueryHistory (NormalizedIntent);
            END
            """;

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(sql);
    }

    // Looks for a previous question that is, after normalizing
    // for case/whitespace/punctuation, an exact repeat. Only an
    // exact match is used (no fuzzy or semantic matching) so a
    // cache hit can never silently reuse the wrong SQL for a
    // question that only sounds similar.
    public async Task<AiHistoryRecord?> FindExactMatchAsync(
        string normalizedQuestion)
    {
        const string sql = """
            SELECT TOP 1
                Id,
                Question,
                RequiresDatabase,
                GeneratedSql,
                Answer
            FROM AiQueryHistory
            WHERE NormalizedQuestion = @NormalizedQuestion
            ORDER BY LastUsedAt DESC;
            """;

        await using var connection = CreateConnection();

        return await connection.QuerySingleOrDefaultAsync<
            AiHistoryRecord>(
                sql,
                new { NormalizedQuestion = normalizedQuestion });
    }

    // Looks for a previous question whose extracted *intent*
    // (metric/entity/filters/etc., canonicalized to a deterministic
    // string) exactly matches this question's intent. This catches
    // paraphrases ("phone sales" vs "sales for phones") that the
    // plain text match above would miss, without the false-positive
    // risk of embeddings/semantic similarity — the comparison is
    // still an exact string match, just on a normalized
    // representation of meaning instead of raw text.
    public async Task<AiHistoryRecord?> FindByIntentAsync(
        string normalizedIntent)
    {
        if (string.IsNullOrWhiteSpace(normalizedIntent))
        {
            return null;
        }

        const string sql = """
            SELECT TOP 1
                Id,
                Question,
                RequiresDatabase,
                GeneratedSql,
                Answer
            FROM AiQueryHistory
            WHERE NormalizedIntent = @NormalizedIntent
            ORDER BY LastUsedAt DESC;
            """;

        await using var connection = CreateConnection();

        return await connection.QuerySingleOrDefaultAsync<
            AiHistoryRecord>(
                sql,
                new { NormalizedIntent = normalizedIntent });
    }

    // Returns the most recently-used cached questions so a single
    // OpenAI call can directly judge whether a new question means
    // the same thing as one of them — the actual model deciding
    // equivalence, rather than comparing separately-generated
    // classification fields against each other and hoping they line
    // up. Capped so the candidate list has a bounded, predictable
    // token cost no matter how large history grows.
    public async Task<List<AiHistoryRecord>>
        GetRecentCachedQuestionsAsync(int limit = 60)
    {
        const string sql = """
            SELECT TOP (@Limit)
                Id,
                Question,
                RequiresDatabase,
                GeneratedSql,
                Answer
            FROM AiQueryHistory
            ORDER BY LastUsedAt DESC;
            """;

        await using var connection = CreateConnection();

        var records =
            await connection.QueryAsync<AiHistoryRecord>(
                sql,
                new { Limit = limit });

        return records.ToList();
    }

    public async Task RecordHitAsync(int id)
    {
        const string sql = """
            UPDATE AiQueryHistory
            SET HitCount = HitCount + 1,
                LastUsedAt = @Now
            WHERE Id = @Id;
            """;

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(
            sql,
            new { Id = id, Now = DateTime.UtcNow });
    }

    public async Task SaveAsync(
        string question,
        string normalizedQuestion,
        bool requiresDatabase,
        string? generatedSql,
        string answer,
        string? normalizedIntent = null)
    {
        const string sql = """
            INSERT INTO AiQueryHistory
            (
                NormalizedQuestion,
                NormalizedIntent,
                Question,
                RequiresDatabase,
                GeneratedSql,
                Answer,
                HitCount,
                CreatedAt,
                LastUsedAt
            )
            VALUES
            (
                @NormalizedQuestion,
                @NormalizedIntent,
                @Question,
                @RequiresDatabase,
                @GeneratedSql,
                @Answer,
                1,
                @Now,
                @Now
            );
            """;

        await using var connection = CreateConnection();

        var now = DateTime.UtcNow;

        await connection.ExecuteAsync(
            sql,
            new
            {
                NormalizedQuestion = normalizedQuestion,
                NormalizedIntent = normalizedIntent,
                Question = question,
                RequiresDatabase = requiresDatabase,
                GeneratedSql = generatedSql,
                Answer = answer,
                Now = now
            });
    }
}

public sealed class AiHistoryRecord
{
    public int Id { get; set; }

    public string Question { get; set; } = string.Empty;

    public bool RequiresDatabase { get; set; }

    public string? GeneratedSql { get; set; }

    public string Answer { get; set; } = string.Empty;
}
