namespace InventoryManagement.Models;

public class SaleDetailsViewModel
{
    public int Id { get; set; }

    public string InvoiceNumber { get; set; }
        = string.Empty;

    public string CustomerName { get; set; }
        = string.Empty;

    public DateTime SaleDate { get; set; }

    public decimal Total { get; set; }

    public List<SaleDetailsItemViewModel> Items { get; set; }
        = [];
}

public class SaleDetailsItemViewModel
{
    public int ProductId { get; set; }

    public string ProductName { get; set; }
        = string.Empty;

    public decimal UnitPrice { get; set; }

    public int Quantity { get; set; }

    public decimal LineTotal { get; set; }
}