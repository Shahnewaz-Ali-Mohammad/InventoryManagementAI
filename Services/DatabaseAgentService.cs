using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using InventoryManagement.Data;
using InventoryManagement.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace InventoryManagement.Services;

public class DatabaseAgentService
{
    private readonly string _openAiApiKey;
    private readonly string _openAiBaseUrl;
    private readonly string _modelName;
    private readonly string _mcpUrl;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AiQueryHistoryRepository _historyRepository;
    private readonly ILogger<DatabaseAgentService> _logger;

    private static readonly JsonSerializerOptions
        JsonOptions =
            new()
            {
                PropertyNameCaseInsensitive = true
            };

    public DatabaseAgentService(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        AiQueryHistoryRepository historyRepository,
        ILogger<DatabaseAgentService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _historyRepository = historyRepository;
        _logger = logger;

        _openAiApiKey =
            configuration["OpenAI:ApiKey"]
            ?? throw new InvalidOperationException(
                "OpenAI:ApiKey is not configured. " +
                "Set it via 'dotnet user-secrets set \"OpenAI:ApiKey\" \"<key>\"'.");

        _openAiBaseUrl =
            configuration["OpenAI:BaseUrl"]
            ?? "https://api.openai.com/v1/";

        _modelName =
            configuration["OpenAI:Model"]
            ?? "gpt-4o-mini";

        _mcpUrl =
            configuration["McpServer:Url"]
            ?? "http://localhost:3001/";
    }

    public async Task<AiAnswer> AskAsync(
        string question,
        IReadOnlyList<ConversationTurn>? recentHistory = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return new AiAnswer("Please enter a question.");
        }

        question = question.Trim();

        var normalizedQuestion =
            Normalize(question);

        // Exact-repeat lookup. Only an exact match (after
        // normalizing case/whitespace/punctuation) is reused —
        // never a "similar" one — so a cache hit can never
        // silently answer a different question than the one
        // actually asked.
        var cached =
            await _historyRepository.FindExactMatchAsync(
                normalizedQuestion);

        await using var mcpClient =
            await CreateMcpClientAsync(
                cancellationToken);

        if (cached is not null)
        {
            await _historyRepository.RecordHitAsync(cached.Id);

            if (!cached.RequiresDatabase)
            {
                // Not data-dependent (chit-chat, capability
                // questions, etc.) — safe to reuse verbatim.
                return new AiAnswer(cached.Answer);
            }

            if (!string.IsNullOrWhiteSpace(cached.GeneratedSql))
            {
                // Reuse the known-good SQL, but always re-run it
                // live and re-summarize from fresh results, so a
                // cache hit never shows stale numbers.
                return await ExecuteAndExplainAsync(
                    mcpClient,
                    question,
                    cached.GeneratedSql,
                    cancellationToken);
            }
        }

        // Fetch the schema once, up front, via the MCP server (not
        // an OpenAI call — no token cost). It's used both to ground
        // the cheap intent check below and, on a miss, the full SQL
        // generation call, so it's only ever fetched once per
        // question either way.
        var schemaResult =
            await mcpClient.CallToolAsync(
                "get_database_schema",
                cancellationToken:
                    cancellationToken);

        if (schemaResult.IsError == true)
        {
            return new AiAnswer(
                "I could not read the database schema. " +
                "Please check the MCP server.");
        }

        var schema =
            GetToolPayload(schemaResult);

        // The free exact-text match above missed (question was
        // worded differently from anything asked before). Before
        // paying for full SQL generation, run a cheap, but properly
        // grounded, intent-classification call: real schema, real
        // business-rule definitions, and a fixed vocabulary — the
        // same kind of grounding that makes the full SQL-generation
        // call consistent, just without the SQL-writing rules and
        // worked SQL examples that make that call expensive. If the
        // canonicalized intent matches a prior question's, reuse its
        // SQL and skip full generation entirely.
        var normalizedIntent =
            await TryBuildNormalizedIntentAsync(
                question,
                schema,
                cancellationToken);

        if (!string.IsNullOrWhiteSpace(normalizedIntent))
        {
            var intentMatch =
                await _historyRepository.FindByIntentAsync(
                    normalizedIntent);

            if (intentMatch is not null)
            {
                await _historyRepository.RecordHitAsync(
                    intentMatch.Id);

                if (!intentMatch.RequiresDatabase)
                {
                    return new AiAnswer(intentMatch.Answer);
                }

                if (!string.IsNullOrWhiteSpace(
                        intentMatch.GeneratedSql))
                {
                    return await ExecuteAndExplainAsync(
                        mcpClient,
                        question,
                        intentMatch.GeneratedSql,
                        cancellationToken);
                }
            }
        }

        var plan =
            await CreatePlanAsync(
                question,
                schema,
                recentHistory,
                cancellationToken);

        if (!plan.RequiresDatabase)
        {
            var generalAnswer =
                await AnswerGeneralQuestionAsync(
                    question,
                    cancellationToken);

            await _historyRepository.SaveAsync(
                question,
                normalizedQuestion,
                requiresDatabase: false,
                generatedSql: null,
                answer: generalAnswer,
                normalizedIntent: normalizedIntent);

            return new AiAnswer(generalAnswer);
        }

        if (!string.IsNullOrWhiteSpace(
                plan.ClarificationQuestion))
        {
            // Clarification questions aren't cached — the next
            // question the user asks is the real one to remember.
            return new AiAnswer(plan.ClarificationQuestion);
        }

        if (string.IsNullOrWhiteSpace(plan.Sql))
        {
            return new AiAnswer(
                "I understood that you need database information, " +
                "but I could not create a query.");
        }

        var answer =
            await ExecuteAndExplainAsync(
                mcpClient,
                question,
                plan.Sql,
                cancellationToken);

        if (answer.Columns is not null)
        {
            // Only remember SQL that actually ran successfully.
            await _historyRepository.SaveAsync(
                question,
                normalizedQuestion,
                requiresDatabase: true,
                generatedSql: plan.Sql,
                answer: answer.Text,
                normalizedIntent: normalizedIntent);
        }

        return answer;
    }

    private async Task<AiAnswer> ExecuteAndExplainAsync(
        McpClient mcpClient,
        string question,
        string sql,
        CancellationToken cancellationToken)
    {
        var result =
            await mcpClient.CallToolAsync(
                "execute_read_only_query",
                new Dictionary<string, object?>
                {
                    ["sql"] = sql
                },
                cancellationToken:
                    cancellationToken);

        var payload =
            GetToolPayload(result);

        var queryResult =
            TryParseQueryResult(payload);

        var queryError =
            result.IsError == true
                ? payload
                : queryResult?.ErrorMessage;

        if (queryError is not null)
        {
            return new AiAnswer(
                $"Database query failed.\n\n" +
                $"SQL:\n{sql}\n\n" +
                $"Error:\n{queryError}");
        }

        // For large results, compute up front which rows OpenAI is
        // even allowed to cite individually (see
        // BuildDigestAllowedRowIndices) — the same set gets used
        // both when telling OpenAI what's available to write about,
        // and when checking what it actually wrote, so the two stay
        // consistent.
        var allowedRowIndices =
            queryResult is { Rows.Count: > DigestRowThreshold }
                ? BuildDigestAllowedRowIndices(queryResult)
                : null;

        var rawExplanation =
            await ExplainResultAsync(
                question,
                sql,
                payload,
                queryResult,
                allowedRowIndices,
                cancellationToken);

        // OpenAI never writes literal digits for values that come
        // from the query result — it writes placeholder tokens like
        // {R0.TotalRevenue} instead (see ExplainResultAsync). This
        // substitution step is a plain, deterministic dictionary
        // lookup that drops the real value from the database result
        // into that slot. There is no text to "get wrong": either
        // the placeholder resolves to a real cell and the number is
        // correct by construction, or it doesn't resolve and that's
        // treated the same as an unverifiable claim below. This
        // replaces trying to detect bad formatting after the fact
        // with never letting OpenAI generate the digits at all.
        var (explanation, allPlaceholdersResolved) =
            SubstitutePlaceholders(
                rawExplanation,
                queryResult,
                allowedRowIndices);

        // Second, independent safety net: even though OpenAI is
        // instructed to only use placeholders for result values, an
        // LLM can still slip and write a literal number directly.
        // This check catches that leftover case on the already-
        // substituted text.
        var unverifiedNumber =
            allPlaceholdersResolved
                ? FindUnverifiedNumber(explanation, queryResult)
                : "placeholder";

        if (!allPlaceholdersResolved || unverifiedNumber is not null)
        {
            // Log exactly what OpenAI wrote and why it was rejected,
            // so a rejection can be diagnosed from the real cause
            // instead of guessed at from the generic message the
            // user sees.
            _logger.LogWarning(
                "AI summary withheld for question {Question}. " +
                "AllPlaceholdersResolved={AllResolved}. " +
                "UnverifiedToken={UnverifiedToken}. " +
                "Raw OpenAI text: {RawExplanation}",
                question,
                allPlaceholdersResolved,
                unverifiedNumber,
                rawExplanation);

            explanation =
                "The database returned the result shown in the " +
                "table below. A written summary could not be " +
                "generated because it referenced a figure that " +
                "could not be verified against the actual database " +
                "result, so it was withheld rather than risk " +
                "showing an incorrect number.";
        }

        return new AiAnswer(
            explanation,
            queryResult?.Columns ?? [],
            BuildDisplayRows(queryResult),
            queryResult?.Truncated ?? false,
            sql);
    }

    // Matches the placeholder tokens OpenAI is instructed to use
    // instead of writing digits directly: {R0.ColumnName} for a
    // specific cell, or {RowCount} for the number of rows returned.
    private static readonly Regex PlaceholderPattern =
        new(
            @"\{(?:R(?<row>\d+)\.(?<column>[A-Za-z0-9_]+)|(?<rowcount>RowCount))\}",
            RegexOptions.Compiled);

    // Above this many rows, telling OpenAI "don't cherry-pick
    // arbitrary middle rows" via instructions alone proved
    // unreliable in practice — it kept citing real-but-arbitrary
    // values from the middle of long lists as "significant" even
    // with an explicit rule and a worked example against exactly
    // that pattern. Past this threshold, the set of rows it is even
    // *able* to cite is restricted structurally instead (see
    // BuildDigestAllowedRowIndices) — the same principle already
    // used for numbers: don't rely on discipline, remove the ability
    // to make the mistake.
    private const int DigestRowThreshold = 12;

    // Picks the only rows OpenAI is allowed to reference individually
    // for a large result: whichever row holds the overall highest
    // and overall lowest value for each numeric column (a one-item
    // comparison, which is reliable), plus every row where a numeric
    // column is exactly zero (an unambiguous, mechanically-checkable
    // fact, not a judgment call — this is what supports call-outs
    // like "these items are out of stock"). Every other row is
    // simply not made available to cite by name.
    private static HashSet<int> BuildDigestAllowedRowIndices(
        QueryResultPayload queryResult)
    {
        var allowed = new HashSet<int>();

        foreach (var column in queryResult.Columns)
        {
            int? maxRow = null;
            int? minRow = null;
            decimal? maxValue = null;
            decimal? minValue = null;

            for (var rowIndex = 0;
                 rowIndex < queryResult.Rows.Count;
                 rowIndex++)
            {
                if (!queryResult.Rows[rowIndex].TryGetValue(
                        column,
                        out var cell)
                    || cell.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var numericValue = cell.GetDecimal();

                if (maxValue is null || numericValue > maxValue)
                {
                    maxValue = numericValue;
                    maxRow = rowIndex;
                }

                if (minValue is null || numericValue < minValue)
                {
                    minValue = numericValue;
                    minRow = rowIndex;
                }

                if (numericValue == 0)
                {
                    allowed.Add(rowIndex);
                }
            }

            if (maxRow is not null)
            {
                allowed.Add(maxRow.Value);
            }

            if (minRow is not null)
            {
                allowed.Add(minRow.Value);
            }
        }

        return allowed;
    }

    // Replaces every placeholder token with the real value straight
    // from the query result. Returns false for allResolved if any
    // placeholder referenced a row/column that doesn't actually
    // exist, or — when allowedRowIndices is supplied (large-result
    // digest mode) — referenced a row that wasn't made available to
    // cite. Either way, OpenAI's placeholder didn't resolve, and the
    // caller treats that the same as an unverifiable number rather
    // than showing a broken "{R3.Foo}" token to the user. This is
    // what makes the row restriction a hard guarantee rather than a
    // request: even if OpenAI ignores the instructions and guesses a
    // row index that was never listed, it simply won't resolve.
    private static (string Text, bool AllResolved) SubstitutePlaceholders(
        string text,
        QueryResultPayload? queryResult,
        HashSet<int>? allowedRowIndices)
    {
        var allResolved = true;

        var substituted =
            PlaceholderPattern.Replace(text, match =>
            {
                if (match.Groups["rowcount"].Success)
                {
                    return
                        (queryResult?.Rows.Count ?? 0)
                            .ToString(CultureInfo.InvariantCulture);
                }

                if (queryResult is null
                    || !int.TryParse(
                        match.Groups["row"].Value,
                        out var rowIndex)
                    || rowIndex < 0
                    || rowIndex >= queryResult.Rows.Count
                    || (allowedRowIndices is not null
                        && !allowedRowIndices.Contains(rowIndex)))
                {
                    allResolved = false;
                    return match.Value;
                }

                var columnName = match.Groups["column"].Value;

                // Case-insensitive lookup: OpenAI is instructed to
                // copy the placeholder token exactly, but an LLM can
                // still "helpfully" normalize casing (e.g. writing
                // {R0.name} instead of {R0.Name}). Matching the
                // column name case-insensitively avoids failing a
                // resolvable placeholder over a harmless casing
                // difference.
                var row = queryResult.Rows[rowIndex];

                var matchingKey =
                    row.Keys.FirstOrDefault(key =>
                        string.Equals(
                            key,
                            columnName,
                            StringComparison.OrdinalIgnoreCase));

                if (matchingKey is null
                    || !row.TryGetValue(matchingKey, out var value))
                {
                    allResolved = false;
                    return match.Value;
                }

                return FormatCell(value);
            });

        return (substituted, allResolved);
    }

    // Builds the exact list of placeholder tokens available for
    // this result, one per cell, so OpenAI has a concrete menu to
    // pick from rather than having to invent row indices or column
    // names itself. When allowedRowIndices is supplied (large-result
    // digest mode), only those rows' cells are listed at all — the
    // other rows are not just discouraged, they are structurally
    // absent from what OpenAI can see and cite in this call.
    private static string BuildPlaceholderReference(
        QueryResultPayload? queryResult,
        HashSet<int>? allowedRowIndices)
    {
        if (queryResult is not { Rows.Count: > 0 })
        {
            return "(no rows returned — no placeholders available)";
        }

        var lines = new List<string>
        {
            $"{{RowCount}} = {queryResult.Rows.Count} " +
                "(the number of rows returned)"
        };

        if (allowedRowIndices is not null)
        {
            lines.Add(
                "(This result has many rows. Only the rows below " +
                "— the overall highest, overall lowest, and any " +
                "zero values — are available to reference " +
                "individually. Other rows exist but are not listed " +
                "here and must not be cited by name or value.)");
        }

        for (var rowIndex = 0;
             rowIndex < queryResult.Rows.Count;
             rowIndex++)
        {
            if (allowedRowIndices is not null
                && !allowedRowIndices.Contains(rowIndex))
            {
                continue;
            }

            foreach (var column in queryResult.Columns)
            {
                if (queryResult.Rows[rowIndex].TryGetValue(
                        column,
                        out var value))
                {
                    lines.Add(
                        $"{{R{rowIndex}.{column}}} = " +
                        FormatCell(value));
                }
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    // Also matches a leading "#" so rank references like "#1" can
    // be recognized and skipped as ordinal language, not a claimed
    // data value.
    private static readonly Regex NumericTokenPattern =
        new(
            @"(?<![\w.])#?\$?\d[\d,]*(\.\d+)?%?(?![\w.])",
            RegexOptions.Compiled);

    private static readonly Regex ListMarkerPattern =
        new(@"^\s*\d+\.\s", RegexOptions.Compiled | RegexOptions.Multiline);

    // Small whole numbers (0-20) are almost always rank, count, or
    // list language in natural writing ("the #1 category", "top 3
    // products", "one of the five categories") rather than a
    // claimed data figure — real hallucinated data values in
    // practice are the larger aggregate numbers (totals, sums,
    // specific amounts), which this still fully checks. Exempting
    // small integers avoids discarding an otherwise-accurate
    // summary just because it used ordinary rank/count wording.
    private const int SmallNumberExemptionCeiling = 20;

    // Returns the first number in the AI's summary that cannot be
    // found anywhere in the actual database result, or null if
    // every number checks out. Numbers used purely as list-item
    // markers ("1.", "2.", ...), rank references ("#1"), or small
    // counts/ordinals are ignored, since those are wording, not
    // claimed facts about the data.
    private static string? FindUnverifiedNumber(
        string explanation,
        QueryResultPayload? queryResult)
    {
        var knownValues =
            BuildKnownNumericValues(queryResult);

        // Strip list-item markers so "1." at the start of a line
        // is never mistaken for a claimed data value.
        var textToCheck =
            ListMarkerPattern.Replace(explanation, "");

        foreach (Match match in
                 NumericTokenPattern.Matches(textToCheck))
        {
            var token = match.Value;

            if (token.StartsWith('#'))
            {
                // Rank reference, e.g. "#1" — not a data claim.
                continue;
            }

            var normalized =
                NormalizeNumericToken(token);

            if (normalized is null)
            {
                continue;
            }

            if (decimal.TryParse(
                    normalized,
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var numericValue)
                && numericValue >= 0
                && numericValue <= SmallNumberExemptionCeiling
                && numericValue == decimal.Truncate(numericValue)
                && !token.Contains('%'))
            {
                // Small whole number, not a percentage — treat as
                // rank/count wording rather than a data claim.
                continue;
            }

            if (!knownValues.Contains(normalized))
            {
                return token;
            }
        }

        return null;
    }

    private static HashSet<string> BuildKnownNumericValues(
        QueryResultPayload? queryResult)
    {
        var knownValues = new HashSet<string>();

        if (queryResult is null)
        {
            return knownValues;
        }

        // The row count itself is a legitimate fact the AI is
        // allowed to state (e.g. "37 products"), even though it
        // is not a cell value.
        knownValues.Add(queryResult.Rows.Count.ToString());

        foreach (var row in queryResult.Rows)
        {
            foreach (var value in row.Values)
            {
                if (value.ValueKind == JsonValueKind.Number)
                {
                    var normalized =
                        NormalizeNumericToken(value.GetRawText());

                    if (normalized is not null)
                    {
                        knownValues.Add(normalized);
                    }

                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var text = value.GetString() ?? string.Empty;

                // A whole string cell that is itself just a number
                // (e.g. an identifier stored as text).
                var wholeValueNormalized =
                    NormalizeNumericToken(text);

                if (wholeValueNormalized is not null)
                {
                    knownValues.Add(wholeValueNormalized);
                }

                // A string cell can also be a name that happens to
                // contain digits (e.g. a test product named
                // "Test Product 29", or a real product like
                // "iPhone 17"). If the AI writes that name out in
                // its summary — which is expected and correct, names
                // are not placeholder values — the digits embedded
                // in it are not a fabricated numeric claim, they are
                // literally part of a value that exists in the
                // database. Extract every numeric token found inside
                // the string so those are recognized as known too.
                foreach (Match embeddedNumber in
                         NumericTokenPattern.Matches(text))
                {
                    var embeddedNormalized =
                        NormalizeNumericToken(embeddedNumber.Value);

                    if (embeddedNormalized is not null)
                    {
                        knownValues.Add(embeddedNormalized);
                    }
                }
            }
        }

        return knownValues;
    }

    // Strips $, commas, and % signs, then re-formats to a
    // canonical decimal string so "12,345.00", "$12345", and
    // "12345" all normalize to the same comparable value. Returns
    // null for text that isn't actually a plain number (dates,
    // GUIDs, non-numeric strings, etc.).
    private static string? NormalizeNumericToken(string token)
    {
        var cleaned =
            token.Trim()
                .TrimEnd('%')
                .Replace("$", "")
                .Replace(",", "");

        return decimal.TryParse(
            cleaned,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var value)
            ? value.ToString(
                "0.####",
                CultureInfo.InvariantCulture)
            : null;
    }

    private static string BuildHistorySection(
        IReadOnlyList<ConversationTurn>? recentHistory)
    {
        if (recentHistory is not { Count: > 0 })
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            "RECENT CONVERSATION (most recent last):"
        };

        foreach (var turn in recentHistory)
        {
            lines.Add($"User asked: {turn.Question}");

            if (!string.IsNullOrWhiteSpace(turn.Sql))
            {
                lines.Add($"SQL used: {turn.Sql}");
            }

            lines.Add($"Answer given: {turn.Answer}");
            lines.Add(string.Empty);
        }

        return string.Join(Environment.NewLine, lines);
    }

    // Command lead-ins that don't change what's actually being
    // asked for ("give me X" and "X" are the same request). Only
    // matched at the very start of the question, and applied
    // repeatedly so stacked phrases ("please can you show me")
    // are fully stripped, not just the first one.
    private static readonly string[] LeadingFillerPatterns =
    [
        @"^please\s+",
        @"^kindly\s+",
        @"^(can|could)\s+you\s+(please\s+)?",
        @"^i\s+(need|want)\s+to\s+see\s+",
        @"^i\s+(need|want)\s+",
        @"^(give|show|tell)\s+(me\s+)?",
        @"^(display|list)\s+"
    ];

    // Known domain nouns whose singular and plural forms should
    // be treated as the same word for matching purposes (e.g.
    // "phone" and "phones" mean the same filter). This is an
    // explicit, hand-picked list rather than generic "strip a
    // trailing s" stemming, because blind stemming breaks on
    // words like "status" or "sales" in ways that are hard to
    // predict — an explicit list has no such surprises.
    private static readonly (string Plural, string Singular)[]
        DomainSynonyms =
        [
            ("phones", "phone"),
            ("laptops", "laptop"),
            ("tablets", "tablet"),
            ("sales", "sale"),
            ("orders", "order"),
            ("products", "product"),
            ("suppliers", "supplier"),
            ("customers", "customer"),
            ("invoices", "invoice"),
            ("purchases", "purchase")
        ];

    private static string Normalize(string question)
    {
        var normalized =
            question.Trim().ToLowerInvariant();

        normalized =
            Regex.Replace(normalized, @"\s+", " ");

        normalized =
            Regex.Replace(normalized, @"[?!.]+$", "");

        // Strip leading filler phrases, repeating in case more
        // than one is stacked at the start of the question.
        var previousLength = -1;

        while (normalized.Length != previousLength)
        {
            previousLength = normalized.Length;

            foreach (var pattern in LeadingFillerPatterns)
            {
                normalized =
                    Regex.Replace(normalized, pattern, "");
            }

            normalized = normalized.Trim();
        }

        // Canonicalize known plural/singular domain nouns so
        // "sales for phones" and "sale for phone" normalize to
        // the same text.
        foreach (var (plural, singular) in DomainSynonyms)
        {
            normalized = Regex.Replace(
                normalized,
                $@"\b{Regex.Escape(plural)}\b",
                singular);
        }

        normalized =
            Regex.Replace(normalized, @"\s+", " ").Trim();

        return normalized;
    }

    // Wraps intent extraction so a failure here (bad JSON, OpenAI
    // hiccup, whatever) never breaks the main flow — it just means
    // this question falls through to full SQL generation like
    // normal, exactly as if intent caching didn't exist.
    private async Task<string?> TryBuildNormalizedIntentAsync(
        string question,
        string schema,
        CancellationToken cancellationToken)
    {
        try
        {
            var intent =
                await ExtractIntentAsync(
                    question,
                    schema,
                    cancellationToken);

            return CanonicalizeIntent(intent);
        }
        catch
        {
            return null;
        }
    }

    // A cheap OpenAI call whose only job is to classify what the
    // question is asking for as a few fixed fields. Grounded with
    // the real database schema and the same business-rule
    // definitions used in SQL generation — not a bare label-guessing
    // task — because that grounding is what made the SQL-generation
    // call consistent across paraphrases, and a thinner, ungrounded
    // version of this same call previously proved inconsistent (it
    // classified near-identical questions differently because it had
    // nothing concrete to anchor its answer to).
    private async Task<QuestionIntent> ExtractIntentAsync(
        string question,
        string schema,
        CancellationToken cancellationToken)
    {
        var prompt =
            $$"""
            Extract the intent of this inventory-database question
            as JSON. Do not answer the question. Do not generate
            SQL. Only classify it.

            Use the database schema below as ground truth for what
            categories, entities, and business concepts actually
            exist — the same way you would if you were about to
            write a query for this question.

            Business definitions (use these to decide which metric
            is actually being asked about):
            - Revenue = SUM(SaleItems.LineTotal).
            - Units sold = SUM(SaleItems.Quantity).
            - Current stock = Products.Quantity.

            Fields:
            - metric: the single measure being asked about. Choose
              exactly one of: revenue, unitsSold, salesSummary,
              stockLevel, orderCount, saleCount, productCount,
              customerCount, supplierCount, averagePrice,
              percentageOfTotal, other, none.
              Use salesSummary specifically for vague requests that
              just want general sales information about something
              without naming a specific number (for example "sale
              info for X", "sell info for X", "how are X sales
              doing", "tell me about X sales") — do not guess between
              revenue and unitsSold for these; salesSummary is the
              correct bucket so equally vague phrasings always
              extract the same way.
            - entity: the primary thing the metric is about. Choose
              exactly one of: product, category, sale, order,
              customer, supplier, invoice, purchase, other, none.
            - filters: an object of restrictions in the question.
              Only these keys are allowed — never invent a new key,
              always reuse one of these even if the wording doesn't
              match exactly: category, product, customer, supplier,
              status. Omit a key entirely if it doesn't apply. Values
              must be short canonical nouns, singular, lowercase (for
              example {"category": "laptop"} not
              {"product": "laptops"} — a product category mentioned
              by name always goes under "category", never "product";
              "product" is only for a specific named item like
              "iPhone 15"). Use an empty object if there are no
              filters at all. Do not include time-range filters here.
            - timeRange: one of: today, thisWeek, lastWeek,
              thisMonth, lastMonth, last30Days, thisYear, lastYear,
              allTime, other, none.
            - groupBy: what the results should be broken down by,
              one of: product, category, month, day, customer,
              supplier, none.
            - aggregation: one of: sum, count, average, min, max,
              none.

            Use lowercase for every value. Use "none" (not null,
            not empty string) for any field that does not apply.
            Ignore politeness words, filler, typos, and phrasing
            style entirely ("please", "pleasee", "kindly", "give me",
            "I am gonna needing", "info", "information", etc.) — none
            of that ever affects any field's value. Two questions
            that a human would consider the same request must always
            produce byte-identical JSON, even if one is polite and
            precise and the other is a typo-ridden run-on sentence.

            Decision rules (apply these before guessing):
            - metric must never be "none" for a question that is
              clearly asking about sales, revenue, or stock for some
              product/category — pick the closest real bucket
              (salesSummary if no specific number is named).
            - Do not guess between revenue and unitsSold when the
              question does not name one specifically. Use
              salesSummary instead — this is what keeps vague
              phrasings consistent with each other.
            - A category name (a general product type like "laptop",
              "phone", "electronics") always makes entity="category"
              and goes in filters as {"category": "..."}. A specific
              named item (a model name, SKU, or exact product title
              like "iPhone 15 Pro") makes entity="product" and goes
              in filters as {"product": "..."}. When in doubt between
              a category and a specific product, treat it as a
              category — most everyday nouns like "laptop" or "phone"
              are categories, not exact product names.

            Worked example (these must all extract identically,
            since they are the same request worded differently):
            "laptop sale info", "sell info for laptop please",
            "give me sell info for laptops pleasee", "i am gonna
            needing laptop sell information please" all extract to:
            {
              "metric": "salesSummary",
              "entity": "category",
              "filters": {"category": "laptop"},
              "timeRange": "none",
              "groupBy": "none",
              "aggregation": "none"
            }

            Return JSON only in exactly this structure:
            {
              "metric": "revenue",
              "entity": "category",
              "filters": {"category": "phone"},
              "timeRange": "lastMonth",
              "groupBy": "none",
              "aggregation": "sum"
            }

            DATABASE SCHEMA:
            {{schema}}

            QUESTION:
            {{question}}
            """;

        var json =
            await AskOpenAiAsync(
                prompt,
                requireJson: true,
                _modelName,
                cancellationToken);

        return
            JsonSerializer.Deserialize<QuestionIntent>(
                json,
                JsonOptions)
            ?? throw new InvalidOperationException(
                "The AI returned an invalid intent.");
    }

    // Produces a deterministic, order-independent string
    // representation of an intent so two extractions of an
    // equivalent question always produce byte-identical text, which
    // is what allows a plain database exact-match lookup to work as
    // the comparison mechanism.
    private static string CanonicalizeIntent(QuestionIntent intent)
    {
        var filters =
            (intent.Filters ?? new Dictionary<string, string>())
                .Where(pair =>
                    !string.IsNullOrWhiteSpace(pair.Key)
                    && !string.IsNullOrWhiteSpace(pair.Value)
                    && !string.Equals(
                        pair.Value.Trim(),
                        "none",
                        StringComparison.OrdinalIgnoreCase))
                .Select(pair =>
                    $"{pair.Key.Trim().ToLowerInvariant()}:" +
                    $"{pair.Value.Trim().ToLowerInvariant()}")
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();

        string Clean(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? "none"
                : value.Trim().ToLowerInvariant();

        return string.Join(
            '|',
            $"metric={Clean(intent.Metric)}",
            $"entity={Clean(intent.Entity)}",
            $"filters={string.Join(',', filters)}",
            $"timerange={Clean(intent.TimeRange)}",
            $"groupby={Clean(intent.GroupBy)}",
            $"aggregation={Clean(intent.Aggregation)}");
    }

    private async Task<SqlPlan> CreatePlanAsync(
        string question,
        string schema,
        IReadOnlyList<ConversationTurn>? recentHistory,
        CancellationToken cancellationToken)
    {
      var historySection =
          BuildHistorySection(recentHistory);

      var prompt =
    $$"""
    You are an autonomous database analyst for Microsoft
    SQL Server.

    Your task is to understand the user's question and decide
    whether live database information is required.

    Use the supplied database schema as the only source of truth
    for table names, column names, data types, and relationships.

    {{historySection}}
    If the current question refers back to the conversation above
    (for example "what about last month", "same thing for
    laptops", "and the lowest one"), use that context to fully
    understand what is being asked before generating SQL. If the
    current question stands on its own, ignore the conversation
    history.

    If database information is required, generate exactly one
    valid Microsoft SQL Server SELECT query.

    SQL dialect rules:
    - Generate Microsoft SQL Server T-SQL only.
    - Never generate MySQL, PostgreSQL, or SQLite syntax.
    - Never use LIMIT.
    - Use SELECT TOP (number) to limit rows.
    - Use DATEADD, DATEDIFF, DATEFROMPARTS, GETDATE, and other
      SQL Server functions when required.
    - Use explicit JOIN conditions based on supplied foreign-key
      relationships.
    - Never reference a table or column absent from the schema.
    - Use aliases for calculated values.

    Calculation rules:
    - Perform totals, counts, averages, minimums, maximums,
      percentages, rankings, and comparisons inside SQL.
    - Never expect the final language model to calculate values
      from multiple rows. This includes percentages and ratios —
      if the question needs a percentage of total, compute it in
      SQL as its own column (see the worked percentage example
      below) rather than leaving it to be estimated in the written
      summary.
    - When the user requests one total, return exactly one
      aggregated row.
    - Do not group a total query unless the user explicitly asks
      for a breakdown.
    - Use SUM for totals.
    - Use COUNT for counts.
    - Use AVG for averages.
    - Use MIN for minimums.
    - Use MAX for maximums.
    - Use TOP with ORDER BY for highest or lowest results.

    Text-matching rules:
    - Never filter text columns (category, name, status, etc.)
      with exact equality unless the user's wording is an exact,
      unambiguous match to a known schema value.
    - For category, product name, customer name, or any other
      free-text filter, use LIKE with wildcards
      (e.g. WHERE Category LIKE '%Phone%') so that plural forms,
      case differences, and minor wording differences still match.
    - Singularize plural user terms before matching
      (e.g. "phones" should match a category value of "Phone").

    Identifier and code lookup rules:
    - When the user supplies a specific code, number, or identifier
      (for example an invoice number, order number, SKU, or ID),
      determine which table and column it actually belongs to by
      matching its exact format against the schema and the sample
      values implied by column names, not by guessing from the
      wording of the question alone (words like "order" or
      "details" do not necessarily mean the PurchaseOrders table).
    - If a schema table's own primary/business identifier column
      (for example InvoiceNumber, OrderNumber, SKU) is described in
      the schema, and the user-supplied value's format matches a
      pattern that column would hold, query that table and column
      first, even if the user's phrasing suggests a different
      table.
    - Search identifier values with LIKE, not exact equality,
      unless the user gives the identifier in the exact case and
      format shown in the schema.
    - If a supplied identifier could plausibly belong to more than
      one table, search the most likely table first based on its
      literal format; only ask for clarification if the format is
      genuinely ambiguous between tables.

    Business rules:
    - Revenue is normally calculated from
      SUM(SaleItems.LineTotal).
    - Units sold are normally calculated from
      SUM(SaleItems.Quantity).
    - Current stock comes from Products.Quantity.
    - Only completed sales should be included in sales analytics
      when the Sales table contains a Status column.
    - Infer business terminology from table names, column names,
      relationships, and the user's complete question.
    - Do not invent a column when the user's wording differs from
      the schema.
    - If two or more schema fields could reasonably match the
      user's meaning, ask one short clarification question instead
      of guessing.

    Date rules:
    - "Last month" means the previous complete calendar month.
    - "This month" means from the first day of the current month
      until now.
    - "Last 30 days" means the rolling previous 30 days.
    - Use half-open date ranges: start date inclusive and end date
      exclusive.

    Security rules:
    - Only one SELECT statement is allowed. The query is rejected
      if it contains a semicolon followed by another statement, or
      any second SELECT that is not part of a subquery, CTE, or
      UNION/UNION ALL inside the same statement.
    - Never generate INSERT, UPDATE, DELETE, DROP, ALTER,
      TRUNCATE, MERGE, EXEC, EXECUTE, SELECT INTO, OPENROWSET,
      or OPENDATASOURCE.
    - Never generate multiple SQL statements.
    - Never include markdown code fences around SQL.

    Combining multiple results in one query:
    - When a question needs more than one result row that would
      normally come from separate queries (for example "highest
      and lowest month", "best and worst product"), return exactly
      one SELECT statement that produces all needed rows together,
      for example using a CTE with UNION ALL, or window functions
      such as ROW_NUMBER/RANK/MIN/MAX with OVER.
    - If combining with UNION or UNION ALL, and a branch uses TOP
      with its own ORDER BY, wrap that branch in parentheses —
      SQL Server requires this or it raises a syntax error.
    - Never split such a question into two semicolon-separated
      SELECT statements.

    Worked examples (patterns only — always use the real schema,
    table names, and column names supplied above, not these names):

    1. "total revenue last month"
       SELECT SUM(si.LineTotal) AS TotalRevenue
       FROM Sales AS s
       JOIN SaleItems AS si ON si.SaleId = s.Id
       WHERE s.Status = 'Completed'
         AND s.SaleDate >= DATEFROMPARTS(
               YEAR(DATEADD(MONTH, -1, GETDATE())),
               MONTH(DATEADD(MONTH, -1, GETDATE())), 1)
         AND s.SaleDate < DATEFROMPARTS(
               YEAR(GETDATE()), MONTH(GETDATE()), 1);

    2. "total sales for phones"
       SELECT SUM(si.LineTotal) AS TotalSales
       FROM Sales AS s
       JOIN SaleItems AS si ON si.SaleId = s.Id
       JOIN Products AS p ON p.Id = si.ProductId
       WHERE s.Status = 'Completed'
         AND p.Category LIKE '%Phone%';

    3. "which month had the highest and lowest sales"
       WITH MonthlySales AS (
           SELECT FORMAT(s.SaleDate, 'yyyy-MM') AS SalesMonth,
                  SUM(si.LineTotal) AS TotalSales
           FROM Sales AS s
           JOIN SaleItems AS si ON si.SaleId = s.Id
           WHERE s.Status = 'Completed'
           GROUP BY FORMAT(s.SaleDate, 'yyyy-MM')
       ),
       Ranked AS (
           SELECT *,
                  ROW_NUMBER() OVER (
                      ORDER BY TotalSales DESC) AS HighRank,
                  ROW_NUMBER() OVER (
                      ORDER BY TotalSales ASC) AS LowRank
           FROM MonthlySales
       )
       SELECT SalesMonth, TotalSales,
              CASE WHEN HighRank = 1 THEN 'Highest'
                   ELSE 'Lowest' END AS Label
       FROM Ranked
       WHERE HighRank = 1 OR LowRank = 1;

    4. "top 5 best selling products"
       SELECT TOP (5) p.Name, SUM(si.Quantity) AS UnitsSold
       FROM SaleItems AS si
       JOIN Products AS p ON p.Id = si.ProductId
       JOIN Sales AS s ON s.Id = si.SaleId
       WHERE s.Status = 'Completed'
       GROUP BY p.Name
       ORDER BY UnitsSold DESC;

    5. "units sold per product, and the overall total" (or any
       question that needs a per-row breakdown AND a true grand
       total together) — compute the grand total inside SQL with
       SUM() OVER(), never leave it to be added up afterward:
       SELECT p.Name, SUM(si.Quantity) AS UnitsSold,
              SUM(SUM(si.Quantity)) OVER () AS GrandTotalUnits
       FROM SaleItems AS si
       JOIN Products AS p ON p.Id = si.ProductId
       JOIN Sales AS s ON s.Id = si.SaleId
       WHERE s.Status = 'Completed'
       GROUP BY p.Name;

    6. "what percentage of revenue does each category make up"
       (or any question needing a percentage-of-total) — compute
       the percentage in SQL as an actual returned value, never
       leave it to be estimated afterward:
       SELECT p.Category,
              SUM(si.LineTotal) AS CategoryRevenue,
              CAST(
                  100.0 * SUM(si.LineTotal)
                  / SUM(SUM(si.LineTotal)) OVER ()
                  AS DECIMAL(5, 2)
              ) AS PercentOfTotal
       FROM Sales AS s
       JOIN SaleItems AS si ON si.SaleId = s.Id
       JOIN Products AS p ON p.Id = si.ProductId
       WHERE s.Status = 'Completed'
       GROUP BY p.Category;

    General-question rules:
    - If the question does not require live database information,
      set requiresDatabase to false.
    - Do not generate SQL for greetings, general conversation,
      capability questions, or conceptual questions.
    - If the database request is genuinely unclear, return a
      concise clarificationQuestion and leave sql empty.

    Return JSON only in exactly this structure:

    {
      "requiresDatabase": true,
      "sql": "SELECT ...",
      "clarificationQuestion": null
    }

    DATABASE SCHEMA:
    {{schema}}

    USER QUESTION:
    {{question}}
    """;

        var json =
            await AskOpenAiAsync(
                prompt,
                requireJson: true,
                _modelName,
                cancellationToken);

        return
            JsonSerializer.Deserialize<SqlPlan>(
                json,
                JsonOptions)
            ?? throw new InvalidOperationException(
                "The AI returned an invalid query plan.");
    }

    private async Task<string>
        ExplainResultAsync(
            string question,
            string sql,
            string result,
            QueryResultPayload? queryResult,
            HashSet<int>? allowedRowIndices,
            CancellationToken cancellationToken)
    {
       if (result.Length > 8_000)
{
    result = result[..8_000];
}

        var placeholderReference =
            BuildPlaceholderReference(queryResult, allowedRowIndices);

        // In digest mode (a large result), the raw row dump is left
        // out entirely — not just discouraged — so there is no way
        // to read a middle-of-the-list number as plain text and copy
        // it in as a literal digit, bypassing the placeholder system
        // altogether. Only the digest facts above are visible to
        // this call; the full table is still shown to the user
        // separately regardless.
        var resultForPrompt =
            allowedRowIndices is not null
                ? "(This result has many rows. The individual rows " +
                  "are not repeated here — use only the AVAILABLE " +
                  "PLACEHOLDERS above, which already contain every " +
                  "fact you are allowed to reference.)"
                : result;

        var prompt =
    $$"""
    You are an inventory data analyst.

    Answer the user's original question using only the
    database result below.

    Note: the individual rows from the database result are already
    shown to the user separately as an actual table. Your job here
    is only to write a short narrative summary alongside that
    table, not to reproduce every row as text.

    NUMBER RULE — this is the most important rule and it is not
    optional:
    - Never write a numeric digit yourself for any value that comes
      from the database result below. Instead, write the exact
      placeholder token for that value from the AVAILABLE
      PLACEHOLDERS list. The real number will be substituted in
      automatically after you respond — you are not able to see or
      predict what the substituted text will look like, so do not
      try to format, round, or abbreviate it yourself. Just place
      the token exactly as given.
    - Example: if AVAILABLE PLACEHOLDERS lists {R0.TotalRevenue},
      and you want to state the total revenue, write
      "Total revenue came to {R0.TotalRevenue}." — not the number
      itself, not "$3,056,884.75", not "$3,056K", not any digits at
      all. Just the token, copied exactly, braces included.
    - The number of rows returned is available as {RowCount} if you
      need to reference how many rows/items/records there are —
      never write that count as a digit either.
    - Small ordinal or rank language that isn't a database value
      (e.g. "the top pick", "the lowest of the group") does not need
      a placeholder — only actual values from the result do.
    - Only use placeholder tokens that appear in the AVAILABLE
      PLACEHOLDERS list below. Never invent a row index or column
      name that isn't listed.
    - Never calculate, sum, average, or otherwise derive a new
      number yourself from multiple rows. Only reference values that
      already exist as their own placeholder in the list below. If
      the database result is a list of individual rows with no
      single total/summary row, do not report an overall total at
      all — there is no placeholder for a number that doesn't exist,
      and inventing one is not allowed. If the user wants a total,
      they will ask a separate question that returns one, computed
      correctly inside SQL.

    Insight quality — go beyond restating the table:
    - Do not just convert each row into a sentence. A useful summary
      points out what's actually notable about the data: what looks
      unusual or worth a second look, how figures relate to each
      other if the relationship is plainly there in the data.
    - If the result is a single number with nothing to compare it
      against, it's fine for the summary to be short — do not pad a
      single-number answer with filler observations that aren't
      actually there in the data.
    - Prefer specific, concrete observations over generic statements
      like "this shows strong performance" — ground every
      observation in an actual placeholder value from the result.

    Ranking rule — this exists because comparing many rows by eye is
    unreliable, the same reason self-calculated totals are banned
    above:
    - When the result has more than a small handful of rows, you may
      state which single row has the overall highest value and which
      single row has the overall lowest value for a given column,
      but only if that is unambiguous from the data. A one-item
      comparison ("which is #1") is reliable; do not go further than
      that.
    - Never claim a 2nd-place, 3rd-place, or any other specific
      ranking position ("following closely behind", "the
      next-highest", "third on the list") across more than a couple
      of rows. Correctly sorting and ranking many rows by reading
      them is not something you can reliably do from a plain
      unordered list, and stating a wrong ranking is just as
      unacceptable as stating a wrong number, even when every
      individual number mentioned is itself real.
    - If the result already comes pre-sorted or already contains an
      explicit rank/position value as its own column (for example a
      query that already used ORDER BY and TOP, or already computed
      a rank), you may describe that order, since it was already
      determined correctly in SQL rather than by you.
    - Do not offer to figure out a ranking yourself as a workaround.
      If a precise top-N ranking would be genuinely useful here and
      the data isn't already sorted for it, simply don't attempt one
      in this summary.
    - Do not call out any other individual row as "significant,"
      "notable," "popular," "worth watching," or similar, beyond the
      one verified highest and one verified lowest. Picking a couple
      of numbers out of a large unordered list and describing them as
      standing out is the same unreliable-by-eye judgment as ranking
      is, just without a number attached — if you have not actually
      confirmed a value is the true highest or lowest, do not imply
      it is exceptional in any way, and do not speculate about why a
      row's value might be what it is (e.g. "likely popular",
      "possibly high demand") when that reason is not stated
      anywhere in the data.

    Worked example of this exact rule (a large unordered stock list
    — this pattern applies to any similar many-row result, not just
    stock levels):
    Given a 49-row result where {R41.CurrentStock} = 100 is the
    highest value and several rows have 0, the CORRECT summary only
    says: "There are 49 products. The highest stock is
    {R41.Name} at {R41.CurrentStock}. Several products are out of
    stock, including {R1.Name}, {R6.Name}, and others." It does NOT
    add a sentence like "Test Product 24 and Test Product 26 also
    have significant quantities, with stocks of 87 and 93" — even
    though 87 and 93 are real numbers, singling them out as
    "significant" is not something you can determine is meaningfully
    true by skimming a 49-row list, so it must be left out entirely.
    Only the one highest, the one lowest, and the full list of
    zero-stock items (an unambiguous, verifiable group, not a
    judgment call) are safe to call out by name.

    Requirements:
    - Give the direct answer first.
    - Summarize the result instead of listing every row again.
    - Mention at most five important observations.
    - Do not repeat identical information.
    - Do not say that the user provided the data.
      The data came from the inventory database.
    - Finish every response with a short conclusion.
    - Do not expose internal reasoning.
    - Use no more than 250 words.
    - This is plain text, not markdown. Never use **, ##, backticks,
      or other markdown symbols for emphasis or headings. Use plain
      sentences and blank lines for structure instead.

    AVAILABLE PLACEHOLDERS (the only tokens you may use for numbers):
    {{placeholderReference}}

    USER QUESTION:
    {{question}}

    SQL USED:
    {{sql}}

    DATABASE RESULT (for your understanding, to decide what to say —
    do not copy digits from here into your response, use the
    placeholders above instead):
    {{resultForPrompt}}
    """;

        return await AskOpenAiAsync(
            prompt,
            requireJson: false,
            _modelName,
            cancellationToken);
    }

    private Task<string>
        AnswerGeneralQuestionAsync(
            string question,
            CancellationToken cancellationToken)
    {
        var prompt =
            $$"""
            You are an assistant for an inventory management
            application. Your scope is strictly limited to:
            - Greetings and small talk about using this app.
            - Questions about products, stock, sales, orders,
              suppliers, customers, or other inventory data.
            - Questions about what you can help with.

            If the user's question is outside that scope (for
            example weather, news, general trivia, coding help,
            personal advice, or anything unrelated to this
            inventory application), do not answer it. Instead,
            politely say that is outside what you can help with
            here, and briefly mention you can answer questions
            about products, stock, sales, and orders instead.

            Answer naturally and directly within scope.
            Understand English, Bengali, and Banglish.
            Reply using the same language as the user.
            Do not expose internal reasoning.
            This is plain text, not markdown. Never use **, ##,
            backticks, or other markdown symbols.

            USER:
            {{question}}
            """;

        return AskOpenAiAsync(
            prompt,
            requireJson: false,
            _modelName,
            cancellationToken);
    }

    private async Task<string> AskOpenAiAsync(
        string prompt,
        bool requireJson,
        string model,
        CancellationToken cancellationToken)
    {
        var client =
            _httpClientFactory.CreateClient();

        client.BaseAddress =
            new Uri(_openAiBaseUrl);

        client.Timeout =
            TimeSpan.FromSeconds(90);

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer",
                _openAiApiKey);

        object request =
            requireJson
                ? new
                {
                    model,

                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = prompt
                        }
                    },

                    temperature = 0,
                    max_tokens = 500,

                    response_format = new
                    {
                        type = "json_object"
                    }
                }
                : new
                {
                    model,

                    messages = new[]
                    {
                        new
                        {
                            role = "user",
                            content = prompt
                        }
                    },

                    temperature = 0.2,
                    max_tokens = 900
                };

        using var response =
            await client.PostAsJsonAsync(
                "chat/completions",
                request,
                cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody =
                await response.Content.ReadAsStringAsync(
                    cancellationToken);

            throw new HttpRequestException(
                $"OpenAI API request failed with status " +
                $"{(int)response.StatusCode}: {errorBody}");
        }

        using var document =
            await JsonDocument.ParseAsync(
                await response.Content
                    .ReadAsStreamAsync(
                        cancellationToken),
                cancellationToken:
                    cancellationToken);

        return
            document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString()
            ?? string.Empty;
    }

    private async Task<McpClient>
        CreateMcpClientAsync(
            CancellationToken cancellationToken)
    {
        var transport =
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(_mcpUrl),

                    TransportMode =
                        HttpTransportMode.StreamableHttp,

                    ConnectionTimeout =
                        TimeSpan.FromSeconds(10)
                });

        return await McpClient.CreateAsync(
            transport,
            cancellationToken:
                cancellationToken);
    }

    private static QueryResultPayload? TryParseQueryResult(
        string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<
                QueryResultPayload>(
                    payload,
                    JsonOptions);
        }
        catch (JsonException)
        {
            // Not JSON, or not the expected shape.
            return null;
        }
    }

    private static List<List<string>>? BuildDisplayRows(
        QueryResultPayload? queryResult)
    {
        if (queryResult?.Rows is not { Count: > 0 }
            || queryResult.Columns.Count == 0)
        {
            return null;
        }

        return queryResult.Rows
            .Select(row =>
                queryResult.Columns
                    .Select(column =>
                        row.TryGetValue(
                            column,
                            out var value)
                            ? FormatCell(value)
                            : string.Empty)
                    .ToList())
            .ToList();
    }

    private static string FormatCell(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Null => string.Empty,
            JsonValueKind.String => value.GetString()
                ?? string.Empty,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.GetRawText(),
            _ => value.GetRawText()
        };
    }

    private static string GetToolPayload(
        CallToolResult result)
    {
        var text =
            result.Content
                .OfType<TextContentBlock>()
                .Select(block => block.Text)
                .FirstOrDefault(value =>
                    !string.IsNullOrWhiteSpace(value));

        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return result.StructuredContent is
            JsonElement structured
                ? structured.GetRawText()
                : string.Empty;
    }

    private sealed class SqlPlan
    {
        public bool RequiresDatabase { get; set; }

        public string Sql { get; set; }
            = string.Empty;

        public string? ClarificationQuestion { get; set; }
    }

    private sealed class QuestionIntent
    {
        public string? Metric { get; set; }

        public string? Entity { get; set; }

        public Dictionary<string, string>? Filters { get; set; }

        public string? TimeRange { get; set; }

        public string? GroupBy { get; set; }

        public string? Aggregation { get; set; }
    }

    private sealed class QueryResultPayload
    {
        public List<string> Columns { get; set; } = [];

        public List<Dictionary<string, JsonElement>>
            Rows { get; set; } = [];

        public bool Truncated { get; set; }

        public string? ErrorMessage { get; set; }
    }
}

public sealed record AiAnswer(
    string Text,
    List<string>? Columns = null,
    List<List<string>>? Rows = null,
    bool Truncated = false,
    string? Sql = null);