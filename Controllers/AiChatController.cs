using System.Text.Json;
using InventoryManagement.Models;
using InventoryManagement.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace InventoryManagement.Controllers;

public class AiChatController : Controller
{
    private const string SessionHistoryKey =
        "AiConversationHistory";

    // How many past turns are shown on the page and kept across
    // requests in this browser session.
    private const int MaxDisplayTurns = 30;

    // How many of the most recent turns are actually sent to the
    // AI as conversation context. Kept much smaller than the
    // display limit to bound token cost — older turns are rarely
    // relevant to understanding the current follow-up anyway.
    private const int MaxContextTurns = 5;

    private readonly DatabaseAgentService
        _databaseAgentService;

    private readonly ILogger<AiChatController>
        _logger;

    public AiChatController(
        DatabaseAgentService databaseAgentService,
        ILogger<AiChatController> logger)
    {
        _databaseAgentService =
            databaseAgentService;

        _logger = logger;
    }

    [HttpGet]
    public IActionResult Index()
    {
        // A normal page load/refresh keeps the existing thread
        // visible instead of wiping it.
        return View(new AiChatViewModel
        {
            History = GetSessionHistory()
        });
    }

    [HttpGet]
    public IActionResult Clear()
    {
        HttpContext.Session.Remove(SessionHistoryKey);

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(
        AiChatViewModel model,
        CancellationToken cancellationToken)
    {
        var history =
            GetSessionHistory();

        if (!ModelState.IsValid)
        {
            model.History = history;

            return View(model);
        }

        try
        {
            var question =
                model.Question.Trim();

            var contextTurns =
                history
                    .Skip(Math.Max(
                        0,
                        history.Count - MaxContextTurns))
                    .ToList();

            var answer =
                await _databaseAgentService.AskAsync(
                    question,
                    contextTurns,
                    cancellationToken);

            history.Add(new ConversationTurn
            {
                Question = question,
                Sql = answer.Sql,
                Answer = answer.Text,
                Columns = answer.Columns,
                Rows = answer.Rows,
                Truncated = answer.Truncated
            });

            while (history.Count > MaxDisplayTurns)
            {
                history.RemoveAt(0);
            }

            SaveSessionHistory(history);

            model.Question = string.Empty;

            ModelState.Remove(
                nameof(model.Question));
        }
        catch (HttpRequestException exception)
        {
            // Log full details server-side only. The user gets a
            // safe, generic message — never the raw exception,
            // which could reveal internal URLs, connection
            // details, or other implementation specifics.
            _logger.LogError(
                exception,
                "Failed to reach OpenAI or the MCP server for " +
                "question: {Question}",
                model.Question);

            ModelState.AddModelError(
                string.Empty,
                "Cannot connect to OpenAI or the MCP server. " +
                "Please try again shortly.");
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "AI Assistant request failed for question: " +
                "{Question}",
                model.Question);

            ModelState.AddModelError(
                string.Empty,
                "Something went wrong while processing your " +
                "question. Please try again.");
        }

        model.History = history;

        return View(model);
    }

    private List<ConversationTurn> GetSessionHistory()
    {
        var json =
            HttpContext.Session.GetString(SessionHistoryKey);

        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<
                List<ConversationTurn>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void SaveSessionHistory(
        List<ConversationTurn> history)
    {
        HttpContext.Session.SetString(
            SessionHistoryKey,
            JsonSerializer.Serialize(history));
    }
}