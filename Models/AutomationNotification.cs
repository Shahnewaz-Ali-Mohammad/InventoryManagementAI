namespace InventoryManagement.Models;

// One result produced by an automation rule firing. Shown to the
// user as an in-app notification list — no email/SMS in this first
// version.
public class AutomationNotification
{
    public int Id { get; set; }

    public int AutomationRuleId { get; set; }

    public string Question { get; set; } = string.Empty;

    public string ResultText { get; set; } = string.Empty;

    public bool IsRead { get; set; }

    public DateTime CreatedAt { get; set; }
}
