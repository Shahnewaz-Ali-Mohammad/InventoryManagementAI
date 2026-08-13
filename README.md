# InventoryManagementAI

An ASP.NET Core inventory management system with a built-in AI assistant that lets users ask natural-language questions about sales and stock data instead of writing SQL or navigating reports manually.

## Features

- **Product & sales management** — track products, stock levels, and sales through standard CRUD views.
- **AI Assistant** — ask questions in plain English (e.g. "what's our total revenue this month?") and get accurate, grounded answers generated from live database data.
- **Hallucination-safe responses** — the assistant never writes a number from memory. Every figure in its answers is substituted in from the actual query result via a placeholder system, so responses cannot contain fabricated or rounded values.
- **Query caching** — repeated or rephrased questions are recognized via AI-driven intent classification and served from cache, reducing redundant API calls.
- **Automations** — schedule recurring AI-generated reports (daily/weekly) using Quartz.NET; results are delivered as in-app notifications.
- **Database browser** — a readable, formatted view of raw database tables for quick inspection.

## How the AI assistant works

1. A user's question is checked against previously answered questions using an AI-generated "intent" — a normalized summary of what's being asked (metric, entity, filters, time range) — so paraphrased repeats of the same question don't trigger a new AI generation.
2. On a cache miss, the assistant retrieves the live database schema via an MCP (Model Context Protocol) server and generates a validated, read-only SQL query.
3. The query is executed and the AI writes a natural-language explanation of the result — using placeholder tokens for every number instead of writing digits directly, which are then deterministically substituted with the real values from the query result. This structurally eliminates the possibility of the AI inventing or misquoting a figure.
4. For large result sets, a "digest mode" restricts which rows the AI can even reference (extremes and zero values only), preventing incorrect ranking or "notable value" claims about non-extreme rows.

## Tech stack

- ASP.NET Core MVC (.NET 10)
- Dapper + SQL Server
- OpenAI API (gpt-4o-mini) via the Model Context Protocol
- Quartz.NET for scheduled background jobs

## Related project

Database access for the AI assistant is provided by a companion MCP server: [InventoryManagementMCP](https://github.com/Shahnewaz-Ali-Mohammad/InventoryManagementMCP), which exposes schema and read-only query tools with SQL validation.
