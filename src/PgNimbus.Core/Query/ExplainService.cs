using System.Text.Json;
using Npgsql;
using PgNimbus.Core.Connections;
using PgNimbus.Core.Localization;

namespace PgNimbus.Core.Query;

/// <summary>A single node in a Postgres query plan tree, as parsed from `EXPLAIN (FORMAT JSON)`.</summary>
public sealed record ExplainNode(
    string NodeType,
    string? RelationName,
    string? Alias,
    string? IndexName,
    string? JoinType,
    string? ScanDirection,
    string? SubplanName,
    string? Strategy,
    string? PartialMode,
    string? Operation,
    bool ParallelAware,
    double StartupCost,
    double TotalCost,
    long PlanRows,
    int PlanWidth,
    double? ActualStartupTimeMs,
    double? ActualTotalTimeMs,
    double? ActualRows,
    long? ActualLoops,
    IReadOnlyList<KeyValuePair<string, string>> Details,
    IReadOnlyList<ExplainNode> Children)
{
    /// <summary>
    /// How the node hangs off its parent, as EXPLAIN names it ("Outer", "Inner",
    /// "InitPlan", "SubPlan", "Member"), or null when the plan doesn't say. An
    /// InitPlan's time is charged to the node that reads its result, so self time
    /// must not subtract it the way it subtracts an ordinary child.
    /// </summary>
    public string? ParentRelationship { get; init; }
}

public sealed record ExplainResult(ExplainNode Root, double? PlanningTimeMs, double? ExecutionTimeMs)
{
    /// <summary>What the plan carries beyond the tree, and what it can't tell (see <see cref="ExplainCapture"/>).</summary>
    public ExplainCapture Capture { get; init; } = ExplainCapture.Unknown;
}

/// <summary>Which EXPLAIN format a plan was read from.</summary>
public enum PlanFormat
{
    Unknown,
    Json,
    Text,
}

/// <summary>
/// The statement-level figures of a plan, and whether a figure was measured at all. A
/// comparison has to tell "zero" from "not captured": <c>FORMAT JSON</c> with BUFFERS
/// prints every counter, zeros included, while the text format prints a <c>Buffers:</c>
/// line only where one is non-zero, so a text plan with none can't say whether BUFFERS
/// was on. Null means "can't tell" throughout.
/// </summary>
public sealed record ExplainCapture
{
    public static readonly ExplainCapture Unknown = new();

    public PlanFormat Format { get; init; }

    /// <summary>
    /// True: the nodes' buffer counters were measured (ANALYZE with BUFFERS), so a missing
    /// counter is a zero. False: they were not. Null: can't tell. Planning counters are
    /// <see cref="PlanningBuffers"/>, apart.
    /// </summary>
    public bool? Buffers { get; init; }

    /// <summary>
    /// The non-default planner settings EXPLAIN (SETTINGS) reported; empty when it was
    /// asked and every setting was the default, null when the plan doesn't say.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>>? Settings { get; init; }

    /// <summary>PostgreSQL 13+'s planning buffer counters, under the node keys ("Shared Hit Blocks", …).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> PlanningBuffers { get; init; } = [];

    /// <summary>JIT's total time, which <see cref="ExplainResult.ExecutionTimeMs"/> includes; null when JIT didn't run.</summary>
    public double? JitMs { get; init; }

    /// <summary>Time spent in triggers, which <see cref="ExplainResult.ExecutionTimeMs"/> includes; null when none fired.</summary>
    public double? TriggerMs { get; init; }
}

/// <summary>
/// The outcome of a live <see cref="ExplainService.ExplainAsync"/>: the parsed tree and
/// the raw <c>FORMAT JSON</c> payload the server returned (kept so the plan can be copied
/// or exported as JSON into external tools like pev2, unchanged).
/// </summary>
public sealed record ExplainRun(ExplainResult Result, string Json)
{
    /// <summary>The server's version ("17.2"), kept with a saved run as part of how it was measured.</summary>
    public string? ServerVersion { get; init; }
}

/// <summary>
/// A plan imported from pasted text (<see cref="ExplainService.Import"/>): the parsed
/// tree, the text the plan pane should display (canonical layout for JSON, the pasted
/// text verbatim for a text import), and the raw JSON when the import was JSON (null for
/// a text import, which has no JSON to copy/export).
/// </summary>
public sealed record ImportedPlan(ExplainResult Result, string DisplayText, string? RawJson);

/// <summary>
/// Runs `EXPLAIN (FORMAT JSON [, ANALYZE])` and parses the resulting plan
/// into a navigable tree, rather than leaving callers to parse Postgres's
/// raw JSON shape themselves.
/// </summary>
public sealed class ExplainService(WriteGatedDataSource dataSource)
{
    private readonly WriteGatedDataSource _dataSource = dataSource;

    /// <summary>
    /// Runs <c>EXPLAIN</c> over exactly one statement. <paramref name="sql"/> may carry
    /// leading comments and a trailing semicolon, but not a second statement: that is
    /// refused with <see cref="ArgumentException"/> before anything reaches the server.
    /// </summary>
    /// <remarks>
    /// The refusal is the fix for the 2026-09 security audit's finding 3. <c>EXPLAIN</c>
    /// plans only the first statement of the text it is given, and Npgsql runs every
    /// statement in a command, so an explain of <c>SELECT 1; CREATE TABLE …</c> planned
    /// the SELECT and created the table (reproduced live); a selection ending in
    /// <c>…; COMMIT;</c> committed the write the ANALYZE path had promised to roll
    /// back. The caller (<c>QueryViewModel.ExplainTarget</c>) splits first and says so
    /// on the status line; this check is what makes the promise hold for every caller.
    /// Both paths also run inside a transaction that is always rolled back: plain
    /// EXPLAIN only plans, but the transaction costs nothing and leaves no path on
    /// which a statement the planner has to run (a <c>CREATE TABLE … AS</c> is
    /// planned; an <c>EXPLAIN</c> of a <c>DO</c> block is a syntax error) could
    /// persist anything.
    /// </remarks>
    /// <summary>True when the server takes <c>EXPLAIN (ANALYZE, IO)</c>, which PostgreSQL 19 added.</summary>
    public static bool SupportsIoOption(Version serverVersion) => serverVersion.Major >= 19;

    public async Task<ExplainRun> ExplainAsync(string sql, bool analyze, CancellationToken ct)
    {
        var statement = SingleStatement(sql);

        // Plain EXPLAIN omits "Planning Time" unless SUMMARY is requested explicitly
        // (ANALYZE defaults SUMMARY to true already, so it's fine either way there).
        // BUFFERS (I/O counters) is the most-requested EXPLAIN option and is what the
        // disk-spill / lossy-bitmap analysis reads; SETTINGS surfaces the non-default
        // planner GUCs that shaped the plan. Both are cheap to always ask for. On
        // PostgreSQL 19+ ANALYZE also asks for IO (each scan's prefetch distance and
        // I/O requests, counted as the reads happen); an older server refuses the
        // option, so it is added only once the connection says which server it is.
        await using var connection = await _dataSource.OpenConnectionAsync(ct);
        var options = analyze
            ? "ANALYZE, FORMAT JSON, BUFFERS true, TIMING true, SETTINGS" + (SupportsIoOption(connection.PostgreSqlVersion) ? ", IO" : "")
            : "FORMAT JSON, SUMMARY, SETTINGS";
        var explainSql = $"EXPLAIN ({options}) {statement}";

        // EXPLAIN ANALYZE *runs* the statement. Wrap it in a transaction we always
        // roll back, so an ANALYZE of an INSERT/UPDATE/DELETE/MERGE (or a
        // data-modifying CTE) never persists its changes — harmless for reads, since
        // a read-only statement has nothing to commit either way. (Non-transactional
        // side effects like nextval() still can't be undone; that's inherent to
        // EXPLAIN ANALYZE.) Plain EXPLAIN rides the same transaction, see the remarks.
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand(explainSql, connection, transaction);
        var json = (string)(await command.ExecuteScalarAsync(ct))!;
        await transaction.RollbackAsync(ct);
        return new ExplainRun(Parse(json), json) { ServerVersion = connection.PostgreSqlVersion.ToString() };
    }

    /// <summary>
    /// The one statement in <paramref name="sql"/>, trimmed and without its trailing
    /// semicolon, or an <see cref="ArgumentException"/> naming how many there are.
    /// Public so the App can refuse with the same words before it calls the server.
    /// </summary>
    public static string SingleStatement(string sql)
    {
        var statements = SqlScriptSplitter.Split(sql);
        return statements.Count switch
        {
            1 => statements[0],
            // No parameter name: the message goes to the status line as it is.
            0 => throw new ArgumentException(Strings.Plan_NothingToExplain),
            var n => throw new ArgumentException(Strings.Plan_OneStatementOnly(n)),
        };
    }

    /// <summary>
    /// Parses the raw `EXPLAIN (FORMAT JSON)` payload. Split out from the DB round-trip
    /// for testability. Tolerant of the shapes external tools/pastes produce: the
    /// standard <c>[{ "Plan": … }]</c> array, a single <c>{ "Plan": … }</c> object, or a
    /// bare plan node (<c>{ "Node Type": … }</c>, with or without the array wrapper).
    /// </summary>
    /// <summary>
    /// The JSON depth a plan may reach. Every plan level is an object and a
    /// <c>"Plans"</c> array, so <c>JsonDocument</c>'s default of 64 held a plan to
    /// about 31 levels, and a join of that many tables failed to show (review of
    /// the 2026-09 audit fixes). 256 is about 127 levels, in line with
    /// <see cref="ExplainPlanTextParser.MaxDepth"/>.
    /// </summary>
    public const int MaxJsonDepth = 256;

    public static ExplainResult Parse(string json)
    {
        try
        {
            return ParseCore(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException
                                   or OverflowException or ArgumentException)
        {
            // Every way the payload can be wrong — not JSON, nested past JsonDocument's
            // depth limit, a property of the wrong kind ("Plan": 5, "Plans": {}), a
            // missing one, a number a long can't hold — is one readable error at the
            // boundary: the import dialog and the Run path catch FormatException only,
            // and anything else used to reach the crash window.
            throw new FormatException(Strings.Plan_InvalidJson(ex.Message), ex);
        }
    }

    private static ExplainResult ParseCore(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        var root = document.RootElement;
        var entry = root.ValueKind == JsonValueKind.Array
            ? (root.GetArrayLength() > 0 ? root[0] : throw new FormatException(Strings.Plan_JsonArrayEmpty))
            : root;

        // The entry is either the wrapper ({ "Plan": …, "Planning Time": … }) or the
        // plan node itself ({ "Node Type": … }) when a tool exported just the tree.
        JsonElement planElement;
        if (entry.TryGetProperty("Plan", out var plan))
        {
            planElement = plan;
        }
        else if (entry.TryGetProperty("Node Type", out _))
        {
            planElement = entry;
        }
        else
        {
            throw new FormatException(Strings.Plan_JsonNoPlan);
        }

        if (planElement.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException(Strings.Plan_JsonPlanNotObject);
        }

        var context = new ParseContext();
        var rootNode = ParseNode(planElement, context);
        var planningBuffers = new List<KeyValuePair<string, string>>();
        if (entry.TryGetProperty("Planning", out var planning) && planning.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in planning.EnumerateObject())
            {
                if (IsBufferCounter(property.Name) && property.Value.ValueKind == JsonValueKind.Number)
                {
                    if (property.Value.GetDouble() != 0)
                    {
                        planningBuffers.Add(new KeyValuePair<string, string>(property.Name, property.Value.GetRawText()));
                    }
                }
            }
        }

        return new ExplainResult(rootNode, GetDouble(entry, "Planning Time"), GetDouble(entry, "Execution Time"))
        {
            Capture = new ExplainCapture
            {
                Format = PlanFormat.Json,
                // FORMAT JSON prints every node counter, zeros included, so their absence
                // means no node was measured: BUFFERS was off, or ANALYZE was (a plain
                // EXPLAIN (BUFFERS) counts planning only).
                Buffers = context.SawBufferCounters,
                Settings = ReadSettings(entry),
                PlanningBuffers = planningBuffers,
                JitMs = entry.TryGetProperty("JIT", out var jit) && jit.ValueKind == JsonValueKind.Object
                        && jit.TryGetProperty("Timing", out var timing) && timing.ValueKind == JsonValueKind.Object
                    ? GetDouble(timing, "Total")
                    : null,
                TriggerMs = ReadTriggerTime(entry),
            },
        };
    }

    /// <summary>The <c>"Settings"</c> object EXPLAIN (SETTINGS) adds: empty when every setting is the default, null when absent.</summary>
    private static IReadOnlyList<KeyValuePair<string, string>>? ReadSettings(JsonElement entry)
    {
        if (!entry.TryGetProperty("Settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var list = new List<KeyValuePair<string, string>>();
        foreach (var setting in settings.EnumerateObject())
        {
            if (RenderDetailValue(setting.Value) is { } value)
            {
                list.Add(new KeyValuePair<string, string>(setting.Name, value));
            }
        }

        return list;
    }

    /// <summary>The summed <c>"Time"</c> of the <c>"Triggers"</c> array an ANALYZE of a write carries, or null when there is none.</summary>
    private static double? ReadTriggerTime(JsonElement entry)
    {
        if (!entry.TryGetProperty("Triggers", out var triggers) || triggers.ValueKind != JsonValueKind.Array
            || triggers.GetArrayLength() == 0)
        {
            return null;
        }

        double total = 0;
        foreach (var trigger in triggers.EnumerateArray())
        {
            if (trigger.ValueKind == JsonValueKind.Object)
            {
                total += GetDouble(trigger, "Time") ?? 0;
            }
        }

        return total;
    }

    /// <summary>A BUFFERS counter key: "Shared Hit Blocks", "Local Written Blocks", "Temp Read Blocks", ….</summary>
    internal static bool IsBufferCounter(string key) =>
        key.EndsWith(" Blocks", StringComparison.Ordinal)
        && (key.StartsWith("Shared ", StringComparison.Ordinal)
            || key.StartsWith("Local ", StringComparison.Ordinal)
            || key.StartsWith("Temp ", StringComparison.Ordinal));

    private sealed class ParseContext
    {
        public bool SawBufferCounters { get; set; }
    }

    /// <summary>
    /// Imports an externally-produced plan pasted by the user — no DB round-trip. Accepts
    /// either <c>FORMAT JSON</c> (the robust interchange format) or <c>FORMAT TEXT</c>
    /// (best-effort, via <see cref="ExplainPlanTextParser"/>), auto-detecting which from
    /// the first non-blank character. <see cref="ImportedPlan.DisplayText"/> is what the
    /// plan pane should show: the canonical text layout for a JSON import, or the pasted
    /// text verbatim for a text import. Throws <see cref="FormatException"/> with a
    /// human-readable message on anything it can't parse, so the import UI can surface it.
    /// </summary>
    public static ImportedPlan Import(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new FormatException(Strings.Plan_NothingToImport);
        }

        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            var result = Parse(trimmed);
            return new ImportedPlan(result, ExplainTextFormatter.Format(result), trimmed);
        }

        var cleaned = ExplainPlanTextParser.Clean(raw);
        return new ImportedPlan(ExplainPlanTextParser.Parse(cleaned), cleaned, RawJson: null);
    }

    /// <summary>
    /// Node properties consumed into first-class <see cref="ExplainNode"/> fields (or deliberately
    /// dropped as noise) — everything else lands in <see cref="ExplainNode.Details"/> so the text
    /// view can show Filter / Sort Key / Hash Cond / … lines the way `EXPLAIN (FORMAT TEXT)` does.
    /// </summary>
    private static readonly HashSet<string> StructuralKeys =
    [
        "Node Type", "Plans",
        "Relation Name", "Function Name", "CTE Name", "Alias", "Index Name",
        "Join Type", "Scan Direction", "Subplan Name", "Strategy", "Partial Mode", "Operation",
        "Parallel Aware", "Async Capable", "Parent Relationship",
        "Startup Cost", "Total Cost", "Plan Rows", "Plan Width",
        "Actual Startup Time", "Actual Total Time", "Actual Rows", "Actual Loops",
    ];

    private static ExplainNode ParseNode(JsonElement element, ParseContext context)
    {
        var children = new List<ExplainNode>();
        if (element.TryGetProperty("Plans", out var childPlans))
        {
            if (childPlans.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException(Strings.Plan_JsonPlansNotArray);
            }

            foreach (var child in childPlans.EnumerateArray())
            {
                if (child.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException(Strings.Plan_JsonChildNotObject);
                }

                children.Add(ParseNode(child, context));
            }
        }

        var details = new List<KeyValuePair<string, string>>();
        foreach (var property in element.EnumerateObject())
        {
            if (StructuralKeys.Contains(property.Name))
            {
                continue;
            }

            // PG 18 stamps "Disabled": false on every node — only a true value is worth a line.
            if (property.Name == "Disabled" && property.Value.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            if (IsBufferCounter(property.Name))
            {
                context.SawBufferCounters = true;
            }

            // BUFFERS (and WAL) emit every counter in FORMAT JSON even when zero (unlike FORMAT
            // TEXT, which hides them). Drop the zero-valued buffer and WAL lines so the text view stays clean;
            // ExplainCapture.Buffers keeps the fact that they were measured.
            if ((property.Name.EndsWith("Blocks", StringComparison.Ordinal) || property.Name.StartsWith("WAL ", StringComparison.Ordinal))
                && property.Value.ValueKind == JsonValueKind.Number
                && property.Value.GetDouble() == 0)
            {
                continue;
            }

            if (RenderDetailValue(property.Value) is { } rendered)
            {
                details.Add(new KeyValuePair<string, string>(property.Name, rendered));
            }
        }

        // A COSTS OFF plan has no cost, rows or width at all, and a hand-edited paste
        // may hold anything, so every figure is optional and read by kind: a missing
        // or wrong-kind value is its zero, never an exception.
        return new ExplainNode(
            GetString(element, "Node Type") ?? throw new FormatException(Strings.Plan_JsonNoNodeType),
            GetString(element, "Relation Name") ?? GetString(element, "Function Name") ?? GetString(element, "CTE Name"),
            GetString(element, "Alias"),
            GetString(element, "Index Name"),
            GetString(element, "Join Type"),
            GetString(element, "Scan Direction"),
            GetString(element, "Subplan Name"),
            GetString(element, "Strategy"),
            GetString(element, "Partial Mode"),
            GetString(element, "Operation"),
            element.TryGetProperty("Parallel Aware", out var pa) && pa.ValueKind == JsonValueKind.True,
            GetDouble(element, "Startup Cost") ?? 0,
            GetDouble(element, "Total Cost") ?? 0,
            // Row counts read as double then truncated / kept fractional deliberately:
            // PostgreSQL 18 reports actual rows averaged over loops with two decimals
            // ("Actual Rows": 7.00) — GetInt64() throws FormatException on those.
            ToLong(GetDouble(element, "Plan Rows")) ?? 0,
            (int)Math.Clamp(ToLong(GetDouble(element, "Plan Width")) ?? 0, int.MinValue, int.MaxValue),
            GetDouble(element, "Actual Startup Time"),
            GetDouble(element, "Actual Total Time"),
            GetDouble(element, "Actual Rows"),
            ToLong(GetDouble(element, "Actual Loops")),
            details,
            children)
        {
            ParentRelationship = GetString(element, "Parent Relationship"),
        };
    }

    /// <summary>A number property, or null when absent or not a number (a string "850" is not one).</summary>
    private static double? GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d)
            ? d
            : null;

    /// <summary>Truncates to a long, saturating instead of overflowing on 1e30 (shared with the text parser).</summary>
    internal static long? ToLong(double? value) => value switch
    {
        null => null,
        { } d when double.IsNaN(d) => 0,
        { } d when d >= long.MaxValue => long.MaxValue,
        { } d when d <= long.MinValue => long.MinValue,
        { } d => (long)d,
    };

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Scalar-ish JSON values render as text; objects (and arrays of them) are skipped as noise.</summary>
    private static string? RenderDetailValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array when value.GetArrayLength() > 0 && value.EnumerateArray().All(IsScalar) =>
            string.Join(", ", value.EnumerateArray().Select(item => RenderDetailValue(item)!)),
        _ => null,
    };

    private static bool IsScalar(JsonElement value) =>
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;
}
