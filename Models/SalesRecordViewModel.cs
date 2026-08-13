namespace InventoryManagement.Models;

public class SaleRecordViewModel
{
    public int Id { get; set; }

    public string InvoiceNumber { get; set; }
        = string.Empty;

    public string CustomerName { get; set; }
        = string.Empty;

    public DateTime SaleDate { get; set; }

    public int ProductCount { get; set; }

    public int TotalQuantity { get; set; }

    public decimal Total { get; set; }
}