using Dapper;
using InventoryManagement.Models;
using Microsoft.Data.SqlClient;

namespace InventoryManagement.Data;

// Persists user-created automation rules ("run this AI question on
// a schedule") and the notifications produced when they fire.
// Follows the same raw-SQL/Dapper pattern as the rest of this app's
// non-EF tables, so it fits alongside AiQueryHistoryRepository.
public class AutomationRepository
{
    private readonly string _connectionString;

    public AutomationRepository(IConfiguration configuration)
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

    public async Task EnsureTablesExistAsync()
    {
        const string sql = """
            IF NOT EXISTS (
                SELECT 1 FROM sys.tables WHERE name = 'AutomationRules'
            )
            BEGIN
                CREATE TABLE AutomationRules
                (
                    Id INT IDENTITY PRIMARY KEY,
                    Question NVARCHAR(MAX) NOT NULL,
                    ScheduleType NVARCHAR(20) NOT NULL,
                    TimeOfDay TIME NOT NULL,
                    DayOfWeek INT NULL,
                    IsEnabled BIT NOT NULL DEFAULT 1,
                    CreatedAt DATETIME2 NOT NULL
                );
            END

            IF NOT EXISTS (
                SELECT 1 FROM sys.tables
                WHERE name = 'AutomationNotifications'
            )
            BEGIN
                CREATE TABLE AutomationNotifications
                (
                    Id INT IDENTITY PRIMARY KEY,
                    AutomationRuleId INT NOT NULL,
                    Question NVARCHAR(MAX) NOT NULL,
                    ResultText NVARCHAR(MAX) NOT NULL,
                    IsRead BIT NOT NULL DEFAULT 0,
                    CreatedAt DATETIME2 NOT NULL
                );

                CREATE INDEX IX_AutomationNotifications_CreatedAt
                    ON AutomationNotifications (CreatedAt DESC);
            END
            """;

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(sql);
    }

    public async Task<List<AutomationRule>> GetAllAsync()
    {
        const string sql = """
            SELECT
                Id,
                Question,
                ScheduleType,
                TimeOfDay,
                DayOfWeek,
                IsEnabled,
                CreatedAt
            FROM AutomationRules
            ORDER BY CreatedAt DESC;
            """;

        await using var connection = CreateConnection();

        var rules =
            await connection.QueryAsync<AutomationRule>(sql);

        return rules.ToList();
    }

    public async Task<AutomationRule?> GetByIdAsync(int id)
    {
        const string sql = """
            SELECT
                Id,
                Question,
                ScheduleType,
                TimeOfDay,
                DayOfWeek,
                IsEnabled,
                CreatedAt
            FROM AutomationRules
            WHERE Id = @Id;
            """;

        await using var connection = CreateConnection();

        return await connection.QuerySingleOrDefaultAsync<
            AutomationRule>(sql, new { Id = id });
    }

    public async Task<int> CreateAsync(AutomationRule rule)
    {
        const string sql = """
            INSERT INTO AutomationRules
            (
                Question,
                ScheduleType,
                TimeOfDay,
                DayOfWeek,
                IsEnabled,
                CreatedAt
            )
            OUTPUT INSERTED.Id
            VALUES
            (
                @Question,
                @ScheduleType,
                @TimeOfDay,
                @DayOfWeek,
                @IsEnabled,
                @CreatedAt
            );
            """;

        await using var connection = CreateConnection();

        rule.CreatedAt = DateTime.UtcNow;

        return await connection.ExecuteScalarAsync<int>(
            sql,
            rule);
    }

    public async Task DeleteAsync(int id)
    {
        const string sql =
            "DELETE FROM AutomationRules WHERE Id = @Id;";

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(sql, new { Id = id });
    }

    public async Task SaveNotificationAsync(
        int automationRuleId,
        string question,
        string resultText)
    {
        const string sql = """
            INSERT INTO AutomationNotifications
            (
                AutomationRuleId,
                Question,
                ResultText,
                IsRead,
                CreatedAt
            )
            VALUES
            (
                @AutomationRuleId,
                @Question,
                @ResultText,
                0,
                @Now
            );
            """;

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(
            sql,
            new
            {
                AutomationRuleId = automationRuleId,
                Question = question,
                ResultText = resultText,
                Now = DateTime.UtcNow
            });
    }

    public async Task<List<AutomationNotification>>
        GetRecentNotificationsAsync(int limit = 30)
    {
        const string sql = """
            SELECT TOP (@Limit)
                Id,
                AutomationRuleId,
                Question,
                ResultText,
                IsRead,
                CreatedAt
            FROM AutomationNotifications
            ORDER BY CreatedAt DESC;
            """;

        await using var connection = CreateConnection();

        var notifications =
            await connection.QueryAsync<AutomationNotification>(
                sql,
                new { Limit = limit });

        return notifications.ToList();
    }
}
