namespace InventoryManagement.Models;

// A user-created "run this AI question automatically" rule. Kept
// deliberately simple for the first version: a daily or weekly
// schedule at a fixed time, no raw cron exposed to the user.
public class AutomationRule
{
    public int Id { get; set; }

    public string Question { get; set; } = string.Empty;

    // "Daily" or "Weekly".
    public string ScheduleType { get; set; } = "Daily";

    // The time of day it should run, e.g. 08:00:00.
    public TimeSpan TimeOfDay { get; set; }

    // Only used when ScheduleType is "Weekly". 0 = Sunday, per
    // System.DayOfWeek.
    public int? DayOfWeek { get; set; }

    public bool IsEnabled { get; set; } = true;

    public DateTime CreatedAt { get; set; }
}
