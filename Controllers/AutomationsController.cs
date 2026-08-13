using InventoryManagement.Data;
using InventoryManagement.Models;
using InventoryManagement.Services;
using Microsoft.AspNetCore.Mvc;

namespace InventoryManagement.Controllers;

public class AutomationsController : Controller
{
    private readonly AutomationRepository _automationRepository;
    private readonly AutomationSchedulerService _schedulerService;
    private readonly ILogger<AutomationsController> _logger;

    public AutomationsController(
        AutomationRepository automationRepository,
        AutomationSchedulerService schedulerService,
        ILogger<AutomationsController> logger)
    {
        _automationRepository = automationRepository;
        _schedulerService = schedulerService;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var model = new AutomationsViewModel
        {
            Rules = await _automationRepository.GetAllAsync(),
            Notifications =
                await _automationRepository
                    .GetRecentNotificationsAsync()
        };

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        AutomationsViewModel model)
    {
        if (!TimeSpan.TryParse(
                model.TimeOfDay,
                out var timeOfDay))
        {
            ModelState.AddModelError(
                nameof(model.TimeOfDay),
                "Please enter a valid time.");
        }

        if (!ModelState.IsValid)
        {
            model.Rules =
                await _automationRepository.GetAllAsync();

            model.Notifications =
                await _automationRepository
                    .GetRecentNotificationsAsync();

            return View(nameof(Index), model);
        }

        try
        {
            var rule = new AutomationRule
            {
                Question = model.Question.Trim(),
                ScheduleType = model.ScheduleType,
                TimeOfDay = timeOfDay,
                DayOfWeek =
                    model.ScheduleType == "Weekly"
                        ? model.DayOfWeek
                        : null,
                IsEnabled = true
            };

            rule.Id =
                await _automationRepository.CreateAsync(rule);

            await _schedulerService.ScheduleAsync(rule);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to create automation for question: " +
                "{Question}",
                model.Question);

            TempData["AutomationError"] =
                "Something went wrong while creating the " +
                "automation. Please try again.";
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        await _schedulerService.UnscheduleAsync(id);

        await _automationRepository.DeleteAsync(id);

        return RedirectToAction(nameof(Index));
    }
}
