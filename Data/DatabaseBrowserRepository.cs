using Dapper;
using InventoryManagement.Models;
using Microsoft.Data.SqlClient;

namespace InventoryManagement.Data;

public class DatabaseBrowserRepository
{
    private readonly string _connectionString;

    public DatabaseBrowserRepository(
        IConfiguration configuration)
    {
        _connectionString =
            configuration.GetConnectionString(
                "InventoryDatabase")
            ?? throw new InvalidOperationException(
                "Inventory database connection " +
                "string was not found.");
    }

    private SqlConnection CreateConnection()
    {
        return new SqlConnection(
            _connectionString);
    }

    public async Task<List<DatabaseTableOption>>
        GetTablesAsync()
    {
        const string sql = """
            SELECT
                schemaInfo.name AS SchemaName,
                tableInfo.name AS TableName
            FROM sys.tables AS tableInfo
            INNER JOIN sys.schemas AS schemaInfo
                ON schemaInfo.schema_id =
                   tableInfo.schema_id
            WHERE tableInfo.is_ms_shipped = 0
              AND tableInfo.name <>
                  '__EFMigrationsHistory'
            ORDER BY
                schemaInfo.name,
                tableInfo.name;
            """;

        await using var connection =
            CreateConnection();

        var tables =
            await connection.QueryAsync<
                DatabaseTableOption>(sql);

        return tables.ToList();
    }

    public async Task<DatabaseTablePageResult?>
        GetTablePageAsync(
            string schemaName,
            string tableName,
            int page,
            int pageSize)
    {
        await using var connection =
            CreateConnection();

        // Confirm that the requested table really exists.
        // This prevents table-name SQL injection.
        const string tableCheckSql = """
            SELECT COUNT(1)
            FROM sys.tables AS tableInfo
            INNER JOIN sys.schemas AS schemaInfo
                ON schemaInfo.schema_id =
                   tableInfo.schema_id
            WHERE schemaInfo.name = @SchemaName
              AND tableInfo.name = @TableName
              AND tableInfo.is_ms_shipped = 0;
            """;

        var tableExists =
            await connection.ExecuteScalarAsync<int>(
                tableCheckSql,
                new
                {
                    SchemaName = schemaName,
                    TableName = tableName
                });

        if (tableExists == 0)
        {
            return null;
        }

        const string columnsSql = """
            SELECT columnInfo.name
            FROM sys.columns AS columnInfo
            INNER JOIN sys.tables AS tableInfo
                ON tableInfo.object_id =
                   columnInfo.object_id
            INNER JOIN sys.schemas AS schemaInfo
                ON schemaInfo.schema_id =
                   tableInfo.schema_id
            WHERE schemaInfo.name = @SchemaName
              AND tableInfo.name = @TableName
            ORDER BY columnInfo.column_id;
            """;

        var columns =
            (
                await connection.QueryAsync<string>(
                    columnsSql,
                    new
                    {
                        SchemaName = schemaName,
                        TableName = tableName
                    })
            )
            .ToList();

        if (columns.Count == 0)
        {
            return null;
        }

        const string primaryKeySql = """
            SELECT TOP (1)
                columnInfo.name
            FROM sys.indexes AS indexInfo
            INNER JOIN sys.index_columns
                AS indexColumn
                ON indexColumn.object_id =
                   indexInfo.object_id
               AND indexColumn.index_id =
                   indexInfo.index_id
            INNER JOIN sys.columns AS columnInfo
                ON columnInfo.object_id =
                   indexColumn.object_id
               AND columnInfo.column_id =
                   indexColumn.column_id
            INNER JOIN sys.tables AS tableInfo
                ON tableInfo.object_id =
                   indexInfo.object_id
            INNER JOIN sys.schemas AS schemaInfo
                ON schemaInfo.schema_id =
                   tableInfo.schema_id
            WHERE schemaInfo.name = @SchemaName
              AND tableInfo.name = @TableName
              AND indexInfo.is_primary_key = 1
            ORDER BY
                indexColumn.key_ordinal;
            """;

        var primaryKey =
            await connection
                .QuerySingleOrDefaultAsync<string>(
                    primaryKeySql,
                    new
                    {
                        SchemaName = schemaName,
                        TableName = tableName
                    });

        // If a table has no primary key,
        // order by its first column.
        var orderColumn =
            primaryKey ?? columns[0];

        var safeSchemaName =
            QuoteSqlIdentifier(schemaName);

        var safeTableName =
            QuoteSqlIdentifier(tableName);

        var safeOrderColumn =
            QuoteSqlIdentifier(orderColumn);

        var countSql =
            $"""
             SELECT COUNT_BIG(1)
             FROM {safeSchemaName}.{safeTableName};
             """;

        var totalRows =
            await connection
                .ExecuteScalarAsync<long>(
                    countSql);

        var totalPages =
            totalRows == 0
                ? 0
                : (int)Math.Ceiling(
                    totalRows /
                    (double)pageSize);

        if (page < 1)
        {
            page = 1;
        }

        if (totalPages > 0
            && page > totalPages)
        {
            page = totalPages;
        }

        var offset =
            (page - 1) * pageSize;

        var dataSql =
            $"""
             SELECT *
             FROM {safeSchemaName}.{safeTableName}
             ORDER BY {safeOrderColumn}
             OFFSET @Offset ROWS
             FETCH NEXT @PageSize ROWS ONLY;
             """;

        var dynamicRows =
            await connection.QueryAsync(
                dataSql,
                new
                {
                    Offset = offset,
                    PageSize = pageSize
                });

        var rows =
            dynamicRows
                .Select(
                    dynamicRow =>
                    {
                        var source =
                            (IDictionary<string, object>)
                            dynamicRow;

                        return source.ToDictionary(
                            item => item.Key,
                            item => (object?)item.Value);
                    })
                .ToList();

        return new DatabaseTablePageResult
        {
            Columns = columns,
            Rows = rows,
            CurrentPage = page,
            TotalPages = totalPages,
            TotalRows = totalRows
        };
    }

    private static string QuoteSqlIdentifier(
        string identifier)
    {
        return
            $"[{identifier.Replace("]", "]]")}]";
    }
}

public class DatabaseTablePageResult
{
    public List<string> Columns { get; set; }
        = [];

    public List<Dictionary<string, object?>>
        Rows
    { get; set; } = [];

    public int CurrentPage { get; set; }

    public int TotalPages { get; set; }

    public long TotalRows { get; set; }
}