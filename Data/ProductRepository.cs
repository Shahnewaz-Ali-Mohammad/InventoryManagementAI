using Dapper;
using InventoryManagement.Models;
using Microsoft.Data.SqlClient;

namespace InventoryManagement.Data;

public class ProductRepository
{
    private readonly string _connectionString;

    public ProductRepository(IConfiguration configuration)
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

    // READ ALL
    public async Task<(
        List<Product> Products,
        List<string> Categories,
        int CurrentPage,
        int TotalPages)> GetFilteredAsync(
            string? searchTerm,
            string? category,
            decimal? minPrice,
            decimal? maxPrice,
            int page,
            int pageSize)
    {
        searchTerm = string.IsNullOrWhiteSpace(searchTerm)
            ? null
            : searchTerm.Trim();

        category = string.IsNullOrWhiteSpace(category)
            ? null
            : category.Trim();

        const string countSql = """
        SELECT COUNT(*)
        FROM Products
        WHERE
            (@SearchTerm IS NULL
                OR Name LIKE '%' + @SearchTerm + '%')
            AND (@Category IS NULL
                OR Category = @Category)
            AND (@MinPrice IS NULL
                OR Price >= @MinPrice)
            AND (@MaxPrice IS NULL
                OR Price <= @MaxPrice);
        """;

        const string productsSql = """
        SELECT Id, Name, Category, Price, Quantity
        FROM Products
        WHERE
            (@SearchTerm IS NULL
                OR Name LIKE '%' + @SearchTerm + '%')
            AND (@Category IS NULL
                OR Category = @Category)
            AND (@MinPrice IS NULL
                OR Price >= @MinPrice)
            AND (@MaxPrice IS NULL
                OR Price <= @MaxPrice)
        ORDER BY Id
        OFFSET @Skip ROWS
        FETCH NEXT @PageSize ROWS ONLY;
        """;

        const string categoriesSql = """
        SELECT DISTINCT Category
        FROM Products
        ORDER BY Category;
        """;

        await using var connection = CreateConnection();

        var filterParameters = new
        {
            SearchTerm = searchTerm,
            Category = category,
            MinPrice = minPrice,
            MaxPrice = maxPrice
        };

        var totalProducts =
            await connection.ExecuteScalarAsync<int>(
                countSql,
                filterParameters);

        var totalPages = (int)Math.Ceiling(
            (double)totalProducts / pageSize);

        if (page < 1)
        {
            page = 1;
        }

        if (totalPages > 0 && page > totalPages)
        {
            page = totalPages;
        }

        var skip = (page - 1) * pageSize;

        var products =
            await connection.QueryAsync<Product>(
                productsSql,
                new
                {
                    SearchTerm = searchTerm,
                    Category = category,
                    MinPrice = minPrice,
                    MaxPrice = maxPrice,
                    Skip = skip,
                    PageSize = pageSize
                });

        var categories =
            await connection.QueryAsync<string>(
                categoriesSql);

        return (
            products.ToList(),
            categories.ToList(),
            page,
            totalPages);
    }

    // READ ONE
    public async Task<Product?> GetByIdAsync(int id)
    {
        const string sql = """
            SELECT Id, Name, Category, Price, Quantity
            FROM Products
            WHERE Id = @Id;
            """;

        await using var connection = CreateConnection();

        return await connection
            .QuerySingleOrDefaultAsync<Product>(
                sql,
                new { Id = id });
    }

    // CREATE
    public async Task CreateAsync(Product product)
    {
        const string sql = """
            INSERT INTO Products
                (Name, Category, Price, Quantity)
            VALUES
                (@Name, @Category, @Price, @Quantity);
            """;

        await using var connection = CreateConnection();

        await connection.ExecuteAsync(sql, product);
    }

    // UPDATE
    public async Task<bool> UpdateAsync(Product product)
    {
        const string sql = """
            UPDATE Products
            SET Name = @Name,
                Category = @Category,
                Price = @Price,
                Quantity = @Quantity
            WHERE Id = @Id;
            """;

        await using var connection = CreateConnection();

        var affectedRows =
            await connection.ExecuteAsync(sql, product);

        return affectedRows > 0;
    }

    // DELETE
    public async Task<bool> DeleteAsync(int id)
    {
        const string sql = """
            DELETE FROM Products
            WHERE Id = @Id;
            """;

        await using var connection = CreateConnection();

        var affectedRows =
            await connection.ExecuteAsync(
                sql,
                new { Id = id });

        return affectedRows > 0;
    }

    public async Task<List<Product>> GetAvailableAsync()
    {
        const string sql = """
            SELECT Id, Name, Category, Price, Quantity
            FROM Products
            WHERE Quantity > 0
            ORDER BY Name;
            """;

        await using var connection =
            CreateConnection();

        var products =
            await connection
                .QueryAsync<Product>(sql);

        return products.ToList();
    }

}