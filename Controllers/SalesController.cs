using InventoryManagement.Data;
using InventoryManagement.Models;
using Microsoft.AspNetCore.Mvc;

namespace InventoryManagement.Controllers;

public class SalesController : Controller
{
    private readonly ProductRepository _productRepository;
    private readonly SaleRepository _saleRepository;

    public SalesController(
        ProductRepository productRepository,
        SaleRepository saleRepository)
    {
        _productRepository = productRepository;
        _saleRepository = saleRepository;
    }

    // GET: /Sales
    public IActionResult Index()
    {
        return View();
    }

    // GET: /Sales/Create
    [HttpGet]
    public async Task<IActionResult> Create()
    {
        var model = new CreateSaleViewModel();

        await LoadProductsAsync(model);

        return View(model);
    }

    // POST: /Sales/Create
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        CreateSaleViewModel model)
    {
        if (model.Items.Count == 0)
        {
            ModelState.AddModelError(
                string.Empty,
                "Add at least one product.");
        }

        if (model.Items.Any(item =>
                item.ProductId <= 0 ||
                item.Quantity <= 0))
        {
            ModelState.AddModelError(
                string.Empty,
                "Every product must have a valid quantity.");
        }

        if (!ModelState.IsValid)
        {
            await LoadProductsAsync(model);

            return View(model);
        }

        try
        {
            var saleId =
                await _saleRepository.CreateSaleAsync(
                    model.CustomerName,
                    model.Items);

            TempData["SuccessMessage"] =
                $"Sale #{saleId} completed successfully.";

            return RedirectToAction(
                nameof(ViewSaleOrders));
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(
                string.Empty,
                exception.Message);

            await LoadProductsAsync(model);

            return View(model);
        }
    }

    // GET: /Sales/ViewSaleOrders
    public async Task<IActionResult> ViewSaleOrders()
    {
        var sales =
            await _saleRepository.GetAllSalesAsync();

        return View(sales);
    }

    // GET: /Sales/Details/5
    public async Task<IActionResult> Details(int? id)
    {
        if (id is null)
        {
            return NotFound();
        }

        var sale =
            await _saleRepository
                .GetSaleDetailsAsync(id.Value);

        if (sale is null)
        {
            return NotFound();
        }

        return View(sale);
    }

    private async Task LoadProductsAsync(
        CreateSaleViewModel model)
    {
        var products =
            await _productRepository.GetAvailableAsync();

        model.AvailableProducts = products
            .Select(product =>
                new AvailableProductViewModel
                {
                    Id = product.Id,
                    Name = product.Name,
                    Price = product.Price,
                    Quantity = product.Quantity
                })
            .ToList();
    }
}