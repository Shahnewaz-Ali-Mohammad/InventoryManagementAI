using System.ComponentModel.DataAnnotations;

namespace InventoryManagement.Models;

public class CreateSaleViewModel
{
    [StringLength(100)]
    [Display(Name = "Customer Name")]
    public string? CustomerName { get; set; }

    [MinLength(
        1,
        ErrorMessage = "Add at least one product.")]
    public List<CreateSaleItemViewModel> Items { get; set; }
        = [];

    public List<AvailableProductViewModel>
        AvailableProducts
    { get; set; } = [];
}

public class CreateSaleItemViewModel
{
    [Range(1, int.MaxValue)]
    public int ProductId { get; set; }

    [Range(
        1,
        int.MaxValue,
        ErrorMessage = "Quantity must be greater than zero.")]
    public int Quantity { get; set; }
}

public class AvailableProductViewModel
{
    public int Id { get; set; }

    public string Name { get; set; }
        = string.Empty;

    public decimal Price { get; set; }

    public int Quantity { get; set; }
}