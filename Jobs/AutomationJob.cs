using InventoryManagement.Data;
using InventoryManagement.Services;
using Quartz;

namespace InventoryManagement.Jobs;

// The actual work that runs when an automation fires. One generic
// job class handles every automation rule — which question to ask
// is read from the JobDataMap at trigger time, not hardcoded here.
public class AutomationJob : IJob
{
    public const string RuleIdKey = "AutomationRuleId";

    private readonly DatabaseAgentService _databaseAgentService;
    private readonly AutomationRepository _automationRepository;
    private readonly ILogger<AutomationJob> _logger;

    public AutomationJob(
        DatabaseAgentService databaseAgentService,
        AutomationRepository automationRepository,
        ILogger<AutomationJob> logger)
    {
        _databaseAgentService = databaseAgentService;
        _automationRepository = automationRepository;
        _logger = logger;
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var ruleId =
            context.JobDetail.JobDataMap.GetInt(RuleIdKey);

        try
        {
            var rule =
                await _automationRepository.GetByIdAsync(ruleId);

            if (rule is null || !rule.IsEnabled)
            {
                // The rule was deleted or disabled after this
                // trigger was scheduled — nothing to do.
                return;
            }

            var answer =
                await _databaseAgentService.AskAsync(
                    rule.Question,
                    cancellationToken:
                        context.CancellationToken);

            await _automationRepository.SaveNotificationAsync(
                rule.Id,
                rule.Question,
                answer.Text);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Automation rule {RuleId} failed to run.",
                ruleId);

            // Still leave a notification behind so the user knows
            // something went wrong instead of silently missing a
            // report.
            await _automationRepository.SaveNotificationAsync(
                ruleId,
                "(automation)",
                "This automation failed to run. Please check the " +
                "server logs for details.");
        }
    }
}
