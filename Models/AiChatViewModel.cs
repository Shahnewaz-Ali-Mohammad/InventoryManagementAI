using System.ComponentModel.DataAnnotations;

namespace InventoryManagement.Models;

public class AiChatViewModel
{
    [Required(ErrorMessage = "Please enter a question.")]
    public string Question { get; set; }
        = string.Empty;

    // The full message thread for this browser session, in
    // order, so previously asked questions stay visible on the
    // page instead of disappearing when a new one is asked.
    public List<ConversationTurn> History { get; set; }
        = [];
}