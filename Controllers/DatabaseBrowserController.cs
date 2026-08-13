using InventoryManagement.Data;
using InventoryManagement.Models;
using Microsoft.AspNetCore.Mvc;

namespace InventoryManagement.Controllers;

public class DatabaseBrowserController
    : Controller
{
    private const int PageSize = 10;

    private readonly DatabaseBrowserRepository
        _repository;

    public DatabaseBrowserController(
        DatabaseBrowserRepository repository)
    {
        _repository = repository;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? table,
        int page = 1)
    {
        var tables =
            await _repository.GetTablesAsync();

        var model =
            new DatabaseTableViewModel
            {
                Tables = tables,
                SelectedTable = table,
                CurrentPage = 1,
                PageSize = PageSize
            };

        if (string.IsNullOrWhiteSpace(table))
        {
            return View(model);
        }

        var selectedTable =
            tables.FirstOrDefault(
                databaseTable =>
                    databaseTable.FullName.Equals(
                        table,
                        StringComparison.OrdinalIgnoreCase));

        if (selectedTable is null)
        {
            return NotFound();
        }

        var result =
            await _repository.GetTablePageAsync(
                selectedTable.SchemaName,
                selectedTable.TableName,
                page,
                PageSize);

        if (result is null)
        {
            return NotFound();
        }

        model.Columns = result.Columns;
        model.Rows = result.Rows;
        model.CurrentPage =
            result.CurrentPage;
        model.TotalPages =
            result.TotalPages;
        model.TotalRows =
            checked((int)result.TotalRows);

        return View(model);
    }
}