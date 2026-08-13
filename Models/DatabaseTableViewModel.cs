namespace InventoryManagement.Models;

public class DatabaseTableViewModel
{
    public List<DatabaseTableOption>
        Tables
    { get; set; } = [];

    public string? SelectedTable { get; set; }

    public List<string>
        Columns
    { get; set; } = [];

    public List<Dictionary<string, object?>>
        Rows
    { get; set; } = [];

    public int CurrentPage { get; set; }

    public int TotalPages { get; set; }

    public int TotalRows { get; set; }

    public int PageSize { get; set; } = 10;
}

public class DatabaseTableOption
{
    public string SchemaName { get; set; }
        = string.Empty;

    public string TableName { get; set; }
        = string.Empty;

    public string FullName =>
        $"{SchemaName}.{TableName}";
}