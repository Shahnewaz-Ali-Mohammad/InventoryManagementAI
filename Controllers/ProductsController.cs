using InventoryManagement.Data;
using InventoryManagement.Models;
using Microsoft.AspNetCore.Mvc;

namespace InventoryManagement.Controllers;

public class ProductsController : Controller
{
    private readonly ProductRepository _repository;

    public ProductsController(
        ProductRepository repository)
    {
        _repository = repository;
    }

    // GET: /Products
    public async Task<IActionResult> Index(
    string? searchTerm,
    string? category,
    decimal? minPrice,
    decimal? maxPrice,
    int page = 1)
    {
        const int pageSize = 2;

        var result =
            await _repository.GetFilteredAsync(
                searchTerm,
                category,
                minPrice,
                maxPrice,
                page,
                pageSize);

        ViewBag.SearchTerm = searchTerm;
        ViewBag.SelectedCategory = category;
        ViewBag.MinPrice = minPrice;
        ViewBag.MaxPrice = maxPrice;
        ViewBag.Categories = result.Categories;
        ViewBag.CurrentPage = result.CurrentPage;
        ViewBag.TotalPages = result.TotalPages;

        return View(result.Products);
    }
    // GET: /Products/Details/5
    public async Task<IActionResult> Details(int? id)
    {
        if (id is null)
        {
            return NotFound();
        }

        var product =
            await _repository.GetByIdAsync(id.Value);

        if (product is null)
        {
            return NotFound();
        }

        return View(product);
    }

    // GET: /Products/Create
    public IActionResult Create()
    {
        return View();
    }

    // POST: /Products/Create
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        Product product)
    {
        if (!ModelState.IsValid)
        {
            return View(product);
        }

        await _repository.CreateAsync(product);

        return RedirectToAction(nameof(Index));
    }

    // GET: /Products/Edit/5
    public async Task<IActionResult> Edit(int? id)
    {
        if (id is null)
        {
            return NotFound();
        }

        var product =
            await _repository.GetByIdAsync(id.Value);

        if (product is null)
        {
            return NotFound();
        }

        return View(product);
    }

    // POST: /Products/Edit/5
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(
        int id,
        Product product)
    {
        if (id != product.Id)
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return View(product);
        }

        var updated =
            await _repository.UpdateAsync(product);

        if (!updated)
        {
            return NotFound();
        }

        return RedirectToAction(nameof(Index));
    }

    // GET: /Products/Delete/5
    public async Task<IActionResult> Delete(int? id)
    {
        if (id is null)
        {
            return NotFound();
        }

        var product =
            await _repository.GetByIdAsync(id.Value);

        if (product is null)
        {
            return NotFound();
        }

        return View(product);
    }

    // POST: /Products/Delete/5
    [HttpPost, ActionName("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(
        int id)
    {
        var deleted =
            await _repository.DeleteAsync(id);

        if (!deleted)
        {
            return NotFound();
        }

        return RedirectToAction(nameof(Index));
    }

}