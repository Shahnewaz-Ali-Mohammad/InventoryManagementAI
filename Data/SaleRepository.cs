using Dapper;
using InventoryManagement.Models;
using Microsoft.Data.SqlClient;

namespace InventoryManagement.Data;

public class SaleRepository
{
    private readonly string _connectionString;

    public SaleRepository(IConfiguration configuration)
    {
        _connectionString =
            configuration.GetConnectionString(
                "InventoryDatabase")
            ?? throw new InvalidOperationException(
                "Connection string not found.");
    }

    private SqlConnection CreateConnection()
    {
        return new SqlConnection(_connectionString);
    }

    public async Task<int> CreateSaleAsync(
        string? customerName,
        IReadOnlyCollection<CreateSaleItemViewModel> items)
    {
        var saleItems = items
            .GroupBy(item => item.ProductId)
            .Select(group =>
                new CreateSaleItemViewModel
                {
                    ProductId = group.Key,
                    Quantity = group.Sum(
                        item => item.Quantity)
                })
            .ToList();

        if (saleItems.Count == 0)
        {
            throw new InvalidOperationException(
                "Add at least one product.");
        }

        if (saleItems.Any(item =>
                item.ProductId <= 0 ||
                item.Quantity <= 0))
        {
            throw new InvalidOperationException(
                "Every product must have a valid quantity.");
        }

        const string updateStockSql = """
            UPDATE Products
            SET Quantity = Quantity - @Quantity
            OUTPUT
                INSERTED.Id,
                INSERTED.Name,
                INSERTED.Category,
                INSERTED.Price,
                INSERTED.Quantity
            WHERE Id = @ProductId
              AND Quantity >= @Quantity;
            """;

        const string insertSaleSql = """
            INSERT INTO Sales
            (
                InvoiceNumber,
                CustomerName,
                SaleDate,
                Total
            )
            OUTPUT INSERTED.Id
            VALUES
            (
                @InvoiceNumber,
                @CustomerName,
                @SaleDate,
                @Total
            );
            """;

        const string insertItemSql = """
            INSERT INTO SaleItems
            (
                SaleId,
                ProductId,
                ProductName,
                UnitPrice,
                Quantity
            )
            VALUES
            (
                @SaleId,
                @ProductId,
                @ProductName,
                @UnitPrice,
                @Quantity
            );
            """;

        await using var connection =
            CreateConnection();

        await connection.OpenAsync();

        await using var transaction =
            await connection.BeginTransactionAsync();

        try
        {
            var verifiedItems =
                new List<(Product Product, int Quantity)>();

            foreach (var item in saleItems)
            {
                var product =
                    await connection
                        .QuerySingleOrDefaultAsync<Product>(
                            updateStockSql,
                            new
                            {
                                item.ProductId,
                                item.Quantity
                            },
                            transaction);

                if (product is null)
                {
                    throw new InvalidOperationException(
                        $"Product {item.ProductId} does not " +
                        "exist or does not have enough stock.");
                }

                verifiedItems.Add(
                    (
                        Product: product,
                        Quantity: item.Quantity
                    ));
            }

            var total = verifiedItems.Sum(item =>
                item.Product.Price * item.Quantity);

            var invoiceNumber =
                $"INV-{DateTime.UtcNow:yyyyMMdd}-" +
                Guid.NewGuid()
                    .ToString("N")[..8]
                    .ToUpperInvariant();

            var saleId =
                await connection.ExecuteScalarAsync<int>(
                    insertSaleSql,
                    new
                    {
                        InvoiceNumber = invoiceNumber,

                        CustomerName =
                            string.IsNullOrWhiteSpace(
                                customerName)
                                ? "Walk-in Customer"
                                : customerName.Trim(),

                        SaleDate = DateTime.UtcNow,
                        Total = total
                    },
                    transaction);

            foreach (var item in verifiedItems)
            {
                await connection.ExecuteAsync(
                    insertItemSql,
                    new
                    {
                        SaleId = saleId,
                        ProductId = item.Product.Id,
                        ProductName = item.Product.Name,
                        UnitPrice = item.Product.Price,
                        Quantity = item.Quantity
                    },
                    transaction);
            }

            await transaction.CommitAsync();

            return saleId;
        }
        catch
        {
            await transaction.RollbackAsync();

            throw;
        }
    }

    public async Task<List<SaleRecordViewModel>>
        GetAllSalesAsync()
    {
        const string sql = """
            SELECT
                s.Id,
                s.InvoiceNumber,
                s.CustomerName,
                s.SaleDate,
                COUNT(si.Id) AS ProductCount,
                COALESCE(SUM(si.Quantity), 0)
                    AS TotalQuantity,
                s.Total
            FROM Sales AS s
            JOIN SaleItems AS si
                ON si.SaleId = s.Id
            GROUP BY
                s.Id,
                s.InvoiceNumber,
                s.CustomerName,
                s.SaleDate,
                s.Total
            ORDER BY
                s.SaleDate DESC,
                s.Id DESC;
            """;

        await using var connection =
            CreateConnection();

        var sales =
            await connection
                .QueryAsync<SaleRecordViewModel>(sql);

        return sales.ToList();
    }

    public async Task<SaleDetailsViewModel?>
        GetSaleDetailsAsync(int saleId)
    {
        const string sql = """
            SELECT
                Id,
                InvoiceNumber,
                CustomerName,
                SaleDate,
                Total
            FROM Sales
            WHERE Id = @SaleId;

            SELECT
                ProductId,
                ProductName,
                UnitPrice,
                Quantity,
                LineTotal
            FROM SaleItems
            WHERE SaleId = @SaleId
            ORDER BY Id;
            """;

        await using var connection =
            CreateConnection();

        using var results =
            await connection.QueryMultipleAsync(
                sql,
                new { SaleId = saleId });

        var sale =
            await results
                .ReadSingleOrDefaultAsync<
                    SaleDetailsViewModel>();

        if (sale is null)
        {
            return null;
        }

        sale.Items =
            (await results.ReadAsync<
                SaleDetailsItemViewModel>())
            .ToList();

        return sale;
    }
}