using System.ComponentModel.DataAnnotations;

namespace InventoryManagement.Models;

public class AutomationsViewModel
{
    public List<AutomationRule> Rules { get; set; } = [];

    public List<AutomationNotification> Notifications { get; set; }
        = [];

    // Fields for the "create new automation" form.
    [Required(ErrorMessage = "Please enter a question.")]
    public string Question { get; set; } = string.Empty;

    public string ScheduleType { get; set; } = "Daily";

    [Required(ErrorMessage = "Please pick a time.")]
    public string TimeOfDay { get; set; } = "08:00";

    // 0 = Sunday .. 6 = Saturday, only used when ScheduleType is
    // "Weekly".
    public int DayOfWeek { get; set; }
}
