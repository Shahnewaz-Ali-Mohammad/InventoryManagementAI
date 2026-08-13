namespace InventoryManagement.Models;

// One remembered question-and-answer pair.
// Used two ways:
// 1. Kept in the browser session (last few turns) and fed back
//    into the AI's prompt so follow-up questions are understood
//    in context, the same way a chat conversation carries memory.
// 2. Persisted in the AiQueryHistory table so an exact repeat of
//    a previous question can reuse its already-generated SQL
//    instead of paying to regenerate it.
public class ConversationTurn
{
    public string Question { get; set; } = string.Empty;

    public string? Sql { get; set; }

    public string Answer { get; set; } = string.Empty;

    // Table data for this turn, kept only for re-rendering the
    // full message thread in the browser. Not sent back to the
    // AI as conversation context — that would waste tokens.
    public List<string>? Columns { get; set; }

    public List<List<string>>? Rows { get; set; }

    public bool Truncated { get; set; }
}
