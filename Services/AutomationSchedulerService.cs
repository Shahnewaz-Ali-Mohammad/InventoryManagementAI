using InventoryManagement.Jobs;
using InventoryManagement.Models;
using Quartz;

namespace InventoryManagement.Services;

// Translates a simple "Daily at 08:00" or "Weekly on Monday at
// 08:00" choice into a real Quartz cron trigger, and wires that
// trigger in/out of the running scheduler at runtime — so creating
// or deleting an automation from the website takes effect
// immediately, without an app restart.
public class AutomationSchedulerService
{
    private readonly ISchedulerFactory _schedulerFactory;

    public AutomationSchedulerService(
        ISchedulerFactory schedulerFactory)
    {
        _schedulerFactory = schedulerFactory;
    }

    // Quartz cron format: seconds minutes hours day-of-month month
    // day-of-week. "?" means "no specific value" and is required in
    // whichever of day-of-month/day-of-week isn't being used.
    public static string BuildCronExpression(AutomationRule rule)
    {
        var hour = rule.TimeOfDay.Hours;
        var minute = rule.TimeOfDay.Minutes;

        if (string.Equals(
                rule.ScheduleType,
                "Weekly",
                StringComparison.OrdinalIgnoreCase)
            && rule.DayOfWeek is not null)
        {
            // Quartz day-of-week: 1 = Sunday .. 7 = Saturday, one
            // higher than .NET's System.DayOfWeek (0 = Sunday).
            var quartzDayOfWeek = rule.DayOfWeek.Value + 1;

            return $"0 {minute} {hour} ? * {quartzDayOfWeek}";
        }

        // Daily at the given time.
        return $"0 {minute} {hour} * * ?";
    }

    private static JobKey BuildJobKey(int ruleId) =>
        new($"automation-{ruleId}", "automations");

    private static TriggerKey BuildTriggerKey(int ruleId) =>
        new($"automation-{ruleId}-trigger", "automations");

    public async Task ScheduleAsync(AutomationRule rule)
    {
        var scheduler =
            await _schedulerFactory.GetScheduler();

        var jobKey = BuildJobKey(rule.Id);
        var triggerKey = BuildTriggerKey(rule.Id);

        // Remove any existing job/trigger for this rule first, so
        // editing a rule's schedule doesn't leave a stale trigger
        // running alongside the new one.
        await scheduler.DeleteJob(jobKey);

        if (!rule.IsEnabled)
        {
            return;
        }

        var job =
            JobBuilder.Create<AutomationJob>()
                .WithIdentity(jobKey)
                .UsingJobData(
                    AutomationJob.RuleIdKey,
                    rule.Id)
                .Build();

        var trigger =
            TriggerBuilder.Create()
                .WithIdentity(triggerKey)
                .WithCronSchedule(BuildCronExpression(rule))
                .Build();

        await scheduler.ScheduleJob(job, trigger);
    }

    public async Task UnscheduleAsync(int ruleId)
    {
        var scheduler =
            await _schedulerFactory.GetScheduler();

        await scheduler.DeleteJob(BuildJobKey(ruleId));
    }

    // Called once at app startup to re-register every enabled rule
    // already saved in the database — Quartz's in-memory scheduler
    // doesn't remember triggers across an app restart on its own.
    public async Task ScheduleAllExistingAsync(
        IEnumerable<AutomationRule> rules)
    {
        foreach (var rule in rules.Where(r => r.IsEnabled))
        {
            await ScheduleAsync(rule);
        }
    }
}
