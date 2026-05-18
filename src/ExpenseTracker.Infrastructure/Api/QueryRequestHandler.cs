using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Api;

/// <summary>
/// Handles /query (SELECT) and /command (safe writes) requests.
/// All logging omits field values to prevent sensitive financial data leakage.
/// </summary>
public sealed partial class QueryRequestHandler
{
    private const int MaxRows = 100;
    private const int QueryTimeoutSeconds = 5;

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "categorize", "set-status", "add-rule", "add-note", "add-category",
        "categorize-matching", "apply-rules", "set-status-matching"
    };

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "NeedsReview", "Reviewed", "Ignored"
    };

    private static readonly Dictionary<string, int> CategoryTypeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Expense"] = 1, ["Income"] = 2, ["Transfer"] = 3
    };

    private static readonly Dictionary<string, int> StatusMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NeedsReview"] = 0, ["Reviewed"] = 1, ["Ignored"] = 2
    };

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IAppLogger _logger;

    public QueryRequestHandler(ISqliteConnectionFactory connectionFactory, IAppLogger logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    /// <summary>
    /// GET /query?sql=SELECT ...
    /// Only SELECT statements are allowed. Results are capped at <see cref="MaxRows"/>.
    /// </summary>
    public async Task HandleQueryAsync(HttpListenerContext ctx)
    {
        var sql = ctx.Request.QueryString["sql"];
        if (string.IsNullOrWhiteSpace(sql))
        {
            await WriteJson(ctx, 400, new { error = "Missing 'sql' query parameter." });
            return;
        }

        if (!IsSelectOnly(sql))
        {
            _logger.Info("QueryServer: rejected non-SELECT query");
            await WriteJson(ctx, 403, new { error = "Only SELECT statements are allowed." });
            return;
        }

        // Log the query structure but not parameter values.
        _logger.Info($"QueryServer: SELECT query ({sql.Length} chars)");

        try
        {
            using var conn = _connectionFactory.CreateOpenConnection();
            var cmd = new CommandDefinition(
                commandText: sql,
                commandTimeout: QueryTimeoutSeconds);

            var rows = (await conn.QueryAsync(cmd)).Take(MaxRows).ToList();

            _logger.Info($"QueryServer: returned {rows.Count} rows");
            await WriteJson(ctx, 200, new { rows, count = rows.Count, truncated = rows.Count == MaxRows });
        }
        catch (Exception ex)
        {
            _logger.Info($"QueryServer: query failed ({ex.GetType().Name})");
            await WriteJson(ctx, 400, new { error = "Query failed. Check SQL syntax and try again." });
        }
    }

    /// <summary>
    /// POST /command with JSON body: { "command": "...", "args": { ... } }
    /// Executes one of the approved parameterized write operations.
    /// </summary>
    public async Task HandleCommandAsync(HttpListenerContext ctx)
    {
        string body;
        using (var reader = new System.IO.StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            body = await reader.ReadToEndAsync();

        CommandRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CommandRequest>(body, JsonOptions);
        }
        catch
        {
            await WriteJson(ctx, 400, new { error = "Invalid JSON body." });
            return;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Command))
        {
            await WriteJson(ctx, 400, new { error = "Missing 'command' field." });
            return;
        }

        if (!AllowedCommands.Contains(request.Command))
        {
            await WriteJson(ctx, 403, new { error = $"Unknown command '{request.Command}'." });
            return;
        }

        _logger.Info($"QueryServer: command={request.Command}");

        try
        {
            var result = request.Command.ToLowerInvariant() switch
            {
                "categorize" => ExecuteCategorize(request.Args),
                "set-status" => ExecuteSetStatus(request.Args),
                "add-rule" => ExecuteAddRule(request.Args),
                "add-note" => ExecuteAddNote(request.Args),
                "add-category" => ExecuteAddCategory(request.Args),
                "categorize-matching" => ExecuteCategorizeMatching(request.Args),
                "apply-rules" => ExecuteApplyRules(request.Args),
                "set-status-matching" => ExecuteSetStatusMatching(request.Args),
                _ => throw new InvalidOperationException("Unknown command")
            };
            await WriteJson(ctx, 200, result);
        }
        catch (ArgumentException ex)
        {
            await WriteJson(ctx, 400, new { error = ex.Message });
        }
        catch (Exception)
        {
            _logger.Info($"QueryServer: command '{request.Command}' failed unexpectedly");
            await WriteJson(ctx, 500, new { error = "Command failed unexpectedly. Check arguments and try again." });
        }
    }

    private object ExecuteCategorize(Dictionary<string, string>? args)
    {
        var txnId = RequireGuid(args, "transactionId");
        var catId = RequireGuid(args, "categoryId");

        using var conn = _connectionFactory.CreateOpenConnection();

        var isSys = conn.QuerySingleOrDefault<int?>(
            "SELECT is_system FROM categories WHERE id = @id", new { id = catId });
        if (isSys == null) throw new ArgumentException($"Category '{catId}' not found.");
        if (isSys == 1) throw new ArgumentException("Cannot assign a system category directly.");

        var affected = conn.Execute(
            "UPDATE transactions SET category_id = @catId, status = 1 WHERE id = @txnId",
            new { catId, txnId });
        if (affected == 0) throw new ArgumentException($"Transaction '{txnId}' not found.");

        var catName = conn.QuerySingle<string>("SELECT name FROM categories WHERE id = @id", new { id = catId });
        return new { ok = true, message = $"Transaction categorized as '{catName}'." };
    }

    private object ExecuteSetStatus(Dictionary<string, string>? args)
    {
        var txnId = RequireGuid(args, "transactionId");
        var statusName = RequireArg(args, "status");

        if (!StatusMap.TryGetValue(statusName, out var statusInt))
            throw new ArgumentException($"Invalid status '{statusName}'. Must be: NeedsReview, Reviewed, Ignored.");

        using var conn = _connectionFactory.CreateOpenConnection();
        var affected = conn.Execute(
            "UPDATE transactions SET status = @status WHERE id = @txnId",
            new { status = statusInt, txnId });
        if (affected == 0) throw new ArgumentException($"Transaction '{txnId}' not found.");

        return new { ok = true, message = $"Transaction status set to '{statusName}'." };
    }

    private object ExecuteAddRule(Dictionary<string, string>? args)
    {
        var name = RequireArg(args, "name");
        var matchText = RequireArg(args, "matchText");
        var catId = RequireGuid(args, "categoryId");
        var priority = 100;
        if (args != null && args.TryGetValue("priority", out var priStr) && int.TryParse(priStr, out var pri))
            priority = pri;

        if (name.Length > 200) throw new ArgumentException("Rule name too long (max 200 chars).");
        if (matchText.Length > 500) throw new ArgumentException("Match text too long (max 500 chars).");

        using var conn = _connectionFactory.CreateOpenConnection();

        var catExists = conn.QuerySingleOrDefault<string?>(
            "SELECT id FROM categories WHERE id = @id", new { id = catId });
        if (catExists == null) throw new ArgumentException($"Category '{catId}' not found.");

        var newId = Guid.NewGuid().ToString();
        conn.Execute(
            "INSERT INTO rules (id, name, match_type, match_text, category_id, priority, enabled) VALUES (@id, @name, 0, @matchText, @catId, @priority, 1)",
            new { id = newId, name, matchText, catId, priority });

        var catName = conn.QuerySingle<string>("SELECT name FROM categories WHERE id = @id", new { id = catId });
        return new { ok = true, id = newId, message = $"Rule '{name}' created → category '{catName}', priority {priority}." };
    }

    private object ExecuteAddNote(Dictionary<string, string>? args)
    {
        var txnId = RequireGuid(args, "transactionId");
        var note = RequireArg(args, "note");

        if (note.Length > 2000) throw new ArgumentException("Note too long (max 2000 chars).");

        using var conn = _connectionFactory.CreateOpenConnection();
        var affected = conn.Execute(
            "UPDATE transactions SET notes = @note WHERE id = @txnId",
            new { note, txnId });
        if (affected == 0) throw new ArgumentException($"Transaction '{txnId}' not found.");

        return new { ok = true, message = "Note updated." };
    }

    private object ExecuteAddCategory(Dictionary<string, string>? args)
    {
        var name = RequireArg(args, "name");
        var typeName = RequireArg(args, "type");

        if (name.Length > 100) throw new ArgumentException("Category name too long (max 100 chars).");
        if (!CategoryTypeMap.TryGetValue(typeName, out var typeInt))
            throw new ArgumentException($"Invalid type '{typeName}'. Must be: Expense, Income, or Transfer.");

        using var conn = _connectionFactory.CreateOpenConnection();

        // Prevent duplicates.
        var existing = conn.QuerySingleOrDefault<string?>(
            "SELECT id FROM categories WHERE name = @name COLLATE NOCASE", new { name });
        if (existing != null)
            throw new ArgumentException($"Category '{name}' already exists (id: {existing}).");

        var newId = Guid.NewGuid().ToString();
        conn.Execute(
            "INSERT INTO categories (id, name, is_system, is_user_editable, type) VALUES (@id, @name, 0, 1, @type)",
            new { id = newId, name, type = typeInt });

        return new { ok = true, id = newId, message = $"Category '{name}' created (type: {typeName})." };
    }

    private object ExecuteCategorizeMatching(Dictionary<string, string>? args)
    {
        var pattern = RequireArg(args, "pattern");
        var catId = RequireGuid(args, "categoryId");

        if (pattern.Length > 500) throw new ArgumentException("Pattern too long (max 500 chars).");

        // Optional: only match transactions with a specific current status.
        int? statusFilter = null;
        if (args != null && args.TryGetValue("status", out var statusStr) && !string.IsNullOrWhiteSpace(statusStr))
        {
            if (!StatusMap.TryGetValue(statusStr, out var s))
                throw new ArgumentException($"Invalid status filter '{statusStr}'. Must be: NeedsReview, Reviewed, Ignored.");
            statusFilter = s;
        }

        using var conn = _connectionFactory.CreateOpenConnection();

        var isSys = conn.QuerySingleOrDefault<int?>(
            "SELECT is_system FROM categories WHERE id = @id", new { id = catId });
        if (isSys == null) throw new ArgumentException($"Category '{catId}' not found.");
        if (isSys == 1) throw new ArgumentException("Cannot assign a system category directly.");

        var sql = statusFilter.HasValue
            ? "UPDATE transactions SET category_id = @catId, status = 1 WHERE normalized_description LIKE @like AND status = @status"
            : "UPDATE transactions SET category_id = @catId, status = 1 WHERE normalized_description LIKE @like";

        var affected = conn.Execute(sql, new { catId, like = $"%{pattern}%", status = statusFilter });

        var catName = conn.QuerySingle<string>("SELECT name FROM categories WHERE id = @id", new { id = catId });
        _logger.Info($"QueryServer: categorize-matching affected {affected} rows");
        return new { ok = true, affected, message = $"{affected} transaction(s) categorized as '{catName}' and marked Reviewed." };
    }

    private object ExecuteApplyRules(Dictionary<string, string>? args)
    {
        // Optional: restrict to only uncategorized transactions.
        var uncategorizedOnly = true;
        if (args != null && args.TryGetValue("uncategorizedOnly", out var uoStr))
            uncategorizedOnly = !string.Equals(uoStr, "false", StringComparison.OrdinalIgnoreCase);

        using var conn = _connectionFactory.CreateOpenConnection();

        // Load all enabled rules ordered by priority (first match wins).
        var rules = conn.Query<(string Id, string MatchText, string CategoryId, int Priority)>(
            "SELECT id, match_text, category_id, priority FROM rules WHERE enabled = 1 ORDER BY priority ASC")
            .ToList();

        if (rules.Count == 0)
            return new { ok = true, affected = 0, rulesApplied = 0, message = "No enabled rules found." };

        // Find the system "Uncategorized" category IDs for filtering.
        var uncategorizedIds = conn.Query<string>(
            "SELECT id FROM categories WHERE is_system = 1 AND type IN (0, 1)")
            .ToHashSet();

        var totalAffected = 0;
        var rulesApplied = 0;

        foreach (var rule in rules)
        {
            var sql = uncategorizedOnly
                ? "UPDATE transactions SET category_id = @catId, status = 1 WHERE normalized_description LIKE @like AND category_id IN @uncatIds"
                : "UPDATE transactions SET category_id = @catId, status = 1 WHERE normalized_description LIKE @like";

            var affected = conn.Execute(sql, new
            {
                catId = rule.CategoryId,
                like = $"%{rule.MatchText}%",
                uncatIds = uncategorizedIds
            });

            if (affected > 0)
            {
                totalAffected += affected;
                rulesApplied++;
            }
        }

        _logger.Info($"QueryServer: apply-rules affected {totalAffected} rows via {rulesApplied} rules");
        return new { ok = true, affected = totalAffected, rulesApplied, totalRules = rules.Count,
            message = $"{totalAffected} transaction(s) categorized by {rulesApplied} of {rules.Count} rules." };
    }

    private object ExecuteSetStatusMatching(Dictionary<string, string>? args)
    {
        var pattern = RequireArg(args, "pattern");
        var statusName = RequireArg(args, "status");

        if (pattern.Length > 500) throw new ArgumentException("Pattern too long (max 500 chars).");
        if (!StatusMap.TryGetValue(statusName, out var statusInt))
            throw new ArgumentException($"Invalid status '{statusName}'. Must be: NeedsReview, Reviewed, Ignored.");

        // Optional: filter by category ID.
        string? catId = null;
        if (args != null && args.TryGetValue("categoryId", out var cid) && !string.IsNullOrWhiteSpace(cid))
        {
            if (!Guid.TryParse(cid, out _))
                throw new ArgumentException($"'categoryId' must be a valid GUID (got '{cid}').");
            catId = cid;
        }

        using var conn = _connectionFactory.CreateOpenConnection();

        var sql = catId != null
            ? "UPDATE transactions SET status = @status WHERE normalized_description LIKE @like AND category_id = @catId"
            : "UPDATE transactions SET status = @status WHERE normalized_description LIKE @like";

        var affected = conn.Execute(sql, new { status = statusInt, like = $"%{pattern}%", catId });

        _logger.Info($"QueryServer: set-status-matching affected {affected} rows");
        return new { ok = true, affected, message = $"{affected} transaction(s) set to '{statusName}'." };
    }

    // ----- Helpers -----

    private static bool IsSelectOnly(string sql)
    {
        var trimmed = sql.TrimStart();
        // Must start with SELECT (or WITH for CTEs).
        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            return false;

        // Reject any write keywords anywhere in the statement.
        return !DangerousKeywordPattern().IsMatch(trimmed);
    }

    [GeneratedRegex(
        @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|ATTACH|DETACH|REINDEX|REPLACE|PRAGMA\s+(?!table_info|database_list))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex DangerousKeywordPattern();

    private static string RequireGuid(Dictionary<string, string>? args, string key)
    {
        var val = RequireArg(args, key);
        if (!Guid.TryParse(val, out _))
            throw new ArgumentException($"'{key}' must be a valid GUID (got '{val}').");
        return val;
    }

    private static string RequireArg(Dictionary<string, string>? args, string key)
    {
        if (args == null || !args.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"Missing required argument '{key}'.");
        return val.Trim();
    }

    private static async Task WriteJson(HttpListenerContext ctx, int statusCode, object data)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json";
        var json = JsonSerializer.Serialize(data, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private sealed class CommandRequest
    {
        public string Command { get; set; } = "";
        public Dictionary<string, string>? Args { get; set; }
    }
}
