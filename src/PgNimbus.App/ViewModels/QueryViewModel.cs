using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Npgsql;
using PgNimbus.Core.Export;
using PgNimbus.Core.Localization;
using PgNimbus.App.Converters;
using PgNimbus.Core.Query;
using PgNimbus.Core.QueryLab;
using PgNimbus.Core.Schema;
using PgNimbus.Core.Settings;

namespace PgNimbus.App.ViewModels;

public sealed partial class QueryViewModel : ObservableObject
{
    /// <summary>
    /// Ceiling on rows kept in memory per result set. Streaming keeps the UI
    /// responsive during a huge SELECT, but every fetched row still lives on
    /// the client - without a cap an unbounded scan of a big table (or a
    /// runaway join) eventually exhausts memory. Past the cap the query is
    /// cancelled server-side via the same path as the Cancel button.
    /// </summary>
    public const int MaxDisplayRows = 100_000;

    /// <summary>
    /// Ceiling on what those rows may weigh, estimated per row as batches arrive
    /// (<see cref="ResultBudget.EstimateRow"/>). Rows were the only bound, and a row
    /// can be anything: <c>SELECT *</c> over the telemetry demo's 37 KB jsonb cells is
    /// several GB at <see cref="MaxDisplayRows"/>, one <c>repeat('x', 500000000)</c> a
    /// gigabyte (security audit 2026-09, finding 16). Past it the query stops and is
    /// cancelled the way the row cap is. A script's sections share one budget of both.
    /// </summary>
    public const long MaxDisplayBytes = 256L * 1024 * 1024;

    /// <summary>
    /// The most columns the results grid builds. A result can claim 1,664 columns
    /// (a hostile server 65,535), and the grid realizes a column object, a header and
    /// a cell per row for each. Rows still hold every value; copy, export and the
    /// cell inspector see all of them.
    /// </summary>
    /// <remarks>
    /// 300, down from 1,000 (2026-09, UI-thread audit): the DataGrid builds a cell
    /// for every column of every row on screen, off screen or not, so a
    /// 1,000-column result was 15,000 cells for fifteen rows: five seconds to show,
    /// three to come back to on a tab switch, and a tenth of a second per row
    /// scrolled into view (headless, Debug). Cost is linear in the columns.
    /// </remarks>
    public const int MaxGridColumns = 300;

    private readonly QueryEngine _engine;
    private readonly ExplainService _explainService;

    // Supplies a catalog-backed reconciler on demand so a failed unquoted query
    // can offer a "did you mean the quoted form?" fix. Null in contexts that
    // don't wire it up (the fix affordance simply never appears).
    private readonly Func<CancellationToken, Task<IdentifierReconciler?>>? _reconcilerFactory;

    private CancellationTokenSource? _cts;
    private IReadOnlyList<ColumnInfo> _columns = [];

    // Live "still running" clock: a UI-thread timer ticks the elapsed time while a
    // query (or EXPLAIN) is in flight, so a slow statement that hasn't produced a
    // batch yet still shows visible progress instead of a frozen "Running…".
    private readonly Stopwatch _runClock = new();
    private DispatcherTimer? _runClockTimer;

    /// <summary>What a fresh scratch tab's editor holds before anyone types in it.</summary>
    public const string ScratchSql = "SELECT 1;";

    [ObservableProperty]
    private string _sql = ScratchSql;

    /// <summary>
    /// The SQL editor's current selection, pushed from the view on every
    /// selection change (null/blank when nothing is highlighted). When set,
    /// <see cref="RunCommand"/> executes just this instead of the whole buffer,
    /// so highlighting one statement out of many and hitting Run runs only it.
    /// Not observable — pure view→VM input state, read at run time.
    /// </summary>
    public string? SelectedSql { get; set; }

    /// <summary>
    /// Where <see cref="SelectedSql"/> starts in the document, pushed with it; null
    /// when the selection is not one contiguous run of the text (a rectangular
    /// selection), which leaves a failed selection run unmarked rather than marked
    /// in the wrong place. Read only to place the error marker.
    /// </summary>
    public int? SelectedSqlOffset { get; set; }

    /// <summary>
    /// Where the last failed run's server error points, in document offsets: the
    /// failing token, which the editor underlines. Null when there is no such place:
    /// no error, no position, an error inside a function body (the server reports
    /// that as an internal position, not a position in the user's text), an Explain
    /// (its sent text has a prefix the user didn't type), or text that changed since
    /// the run. Cleared by the next run and by any edit of the tab's text.
    /// </summary>
    [ObservableProperty]
    private SqlErrorSpan? _errorMarker;

    /// <summary>
    /// The SQL editor's caret offset, pushed from the view as the caret moves.
    /// Read by the Explain commands to pick the statement to explain when nothing
    /// is selected (see <see cref="ExplainTarget"/>). Not observable — pure
    /// view→VM input state, like <see cref="SelectedSql"/>.
    /// </summary>
    public int CaretOffset { get; set; }

    /// <summary>
    /// A caret position the editor should put back the next time it shows this
    /// tab, then forget — set when a closed tab is reopened, so the caret lands
    /// where the user left it rather than at the top. Null the rest of the time,
    /// which leaves tab switching exactly as it was.
    /// </summary>
    public int? PendingCaretOffset { get; set; }

    /// <summary>
    /// True for a tab nobody has put anything into: the scratch text a new tab
    /// opens with (or nothing), no file, no saved-query entry, no chosen name,
    /// no browsed table. Closing one loses nothing, so it is never kept for
    /// Reopen Closed Tab, and on macOS closing the window's only tab when it is
    /// in this state closes the window (MainViewModel.CloseTab).
    /// </summary>
    public bool IsUntouchedScratch =>
        FilePath is null
        && SavedQueryId is null
        && TitleOverride is null
        && BrowsedTableName is null
        && (string.IsNullOrWhiteSpace(Sql) || string.Equals(Sql, ScratchSql, StringComparison.Ordinal));

    [ObservableProperty]
    private string _status = Strings.Results_StatusReady;

    /// <summary>Paints the status-bar message red for error outcomes.</summary>
    [ObservableProperty]
    private bool _hasError;

    // Structured status-bar segments (Files-style): each renders as its own
    // divided segment in the bottom bar; null collapses the segment.
    [ObservableProperty]
    private string? _rowCountText;

    [ObservableProperty]
    private string? _timingText;

    [ObservableProperty]
    private string? _capText;

    [ObservableProperty]
    private bool _isRunning;

    /// <summary>Live elapsed time of the in-flight query ("1.2 s"), ticked while <see cref="IsRunning"/>; null when idle. Drives the status-bar running indicator alongside the indeterminate progress bar.</summary>
    [ObservableProperty]
    private string? _runningElapsedText;

    [ObservableProperty]
    private EditableTableContext? _editContext;

    /// <summary>
    /// Why the current result set is read-only, phrased for the status bar's
    /// tooltip ("Results are read-only: …"). Null when the grid is editable,
    /// when there's no grid to edit (errors, command results), or while a run
    /// is in flight — so the status-bar segment only appears when a user could
    /// reasonably expect to edit and can't.
    /// </summary>
    [ObservableProperty]
    private string? _readOnlyHint;

    /// <summary>Non-null when this tab is in no-SQL "browse a table" mode (status-bar paging shown, header clicks sort server-side).</summary>
    [ObservableProperty]
    private TableBrowseViewModel? _browse;

    // Primary-key columns of the browsed table, re-applied as the edit context
    // after each page load (composing the page SQL clears it via OnSqlChanged).
    private IReadOnlyList<string> _browsePkColumns = [];

    // The browsed table's full column metadata (types, enum labels), carried
    // into each page's edit context so the grid can offer type-aware editors.
    private IReadOnlyList<ColumnDetail> _browseColumns = [];

    // Set while browse mode composes the page SQL, so OnSqlChanged doesn't treat
    // that programmatic write as a manual edit and tear browse mode down.
    private bool _applyingBrowseSql;

    /// <summary>Drives visibility of the status bar's paging segment.</summary>
    public bool IsBrowsing => Browse is not null;

    /// <summary>
    /// The status bar's row-count segment, suppressed in browse mode where the
    /// paging range ("Rows 1–100") already carries the same information — one
    /// fewer segment competing for the bar's width.
    /// </summary>
    public string? RowCountStatusText => ShowsBrowseChrome ? null : RowCountText;

    partial void OnRowCountTextChanged(string? value) => OnPropertyChanged(nameof(RowCountStatusText));

    [ObservableProperty]
    private string _tabTitle = Strings.Results_TabTitle;

    /// <summary>
    /// Fallback tab label used when the SQL names no table to derive a title
    /// from: "Query N" for a scratch tab, or the label of whatever opened the
    /// tab ("customers", "orders · source", "public · new table"). Deliberately
    /// a *fallback* and not an override — a label describes the content the tab
    /// was opened with, so replacing that content with a different query must
    /// rename the tab after the new one instead of leaving the old object's
    /// name on a tab that no longer has anything to do with it.
    /// </summary>
    [ObservableProperty]
    private string _defaultTitle = Strings.Results_TabTitle;

    /// <summary>
    /// A fixed tab label that wins over both the SQL-derived name and
    /// <see cref="DefaultTitle"/>. Reserved for names a *person* chose — the
    /// backing file's name, a saved query's title, an explicit rename — which
    /// is why it survives every later edit to the buffer. It is what the
    /// workspace snapshot persists.
    /// </summary>
    [ObservableProperty]
    private string? _titleOverride;

    /// <summary>
    /// True while this tab's strip entry shows its inline rename box instead of
    /// its label. Driven by <see cref="BeginRename"/> (the tab menu's Rename and
    /// the palette command); the view swaps the two and focuses the box.
    /// </summary>
    [ObservableProperty]
    private bool _isRenaming;

    /// <summary>The rename box's buffer — seeded from the live title, applied on commit.</summary>
    [ObservableProperty]
    private string _renameText = "";

    /// <summary>Opens the inline rename box, pre-filled with the name showing now.</summary>
    public void BeginRename()
    {
        RenameText = TabTitle;
        IsRenaming = true;
    }

    /// <summary>
    /// Applies the rename box's text as this tab's name. A blank entry clears
    /// the custom name rather than leaving a nameless tab: the label goes back
    /// to being derived from the SQL (or "Query N"), which is also how a
    /// rename is undone.
    /// </summary>
    public void CommitRename()
    {
        if (!IsRenaming)
        {
            return;
        }

        IsRenaming = false;
        var name = RenameText.Trim();
        TitleOverride = name.Length == 0 ? null : name;
    }

    /// <summary>Dismisses the rename box, leaving the name as it was.</summary>
    public void CancelRename() => IsRenaming = false;

    /// <summary>
    /// True when the tab's content diverges from its dirty baseline —
    /// surfaced as a dot on the tab. The baseline differs by tab kind (see
    /// <see cref="OnSqlChanged"/>): for a scratch tab (<see cref="FilePath"/>
    /// null) it's "edited since last run"; for a file-backed tab it's
    /// "diverges from what's on disk", independent of whether it's been run.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirtyHint))]
    private bool _isDirty;

    /// <summary>
    /// What the dirty dot means on <em>this</em> tab — the flag covers two
    /// different baselines, so the tooltip has to say which one is meant
    /// instead of guessing at "unsaved changes".
    /// </summary>
    public string DirtyHint => FilePath is null
        ? Strings.Results_DirtyScratch
        : Strings.Results_DirtyFile;

    // The SQL as of the last run; edits away from it mark a scratch tab dirty.
    private string _lastRunSql;

    // The single statement whose rows the grid holds (a whole-buffer, selection
    // or caret run), so an export can run it again for the rows past the cap.
    // Null for a script, which has no one statement to run again.
    private string? _resultSql;

    /// <summary>
    /// Full local path of the file this tab is backed by, or null for a
    /// scratch (never saved/opened-from-disk) tab. Set by <see cref="AttachFile"/>
    /// (open, workspace restore) and <see cref="MarkSaved"/> (save/save-as).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirtyHint))]
    private string? _filePath;

    // The buffer content as of the last load-from/save-to disk for a
    // file-backed tab; the dirty comparison baseline while FilePath is set.
    private string? _lastSavedSql;

    /// <summary>
    /// The file content the dirty dot compares against (null for a scratch tab),
    /// kept with a closed tab so reopening it can re-attach the file without
    /// reading the disk and still show the dot honestly.
    /// </summary>
    public string? FileBaseline => FilePath is null ? null : _lastSavedSql;

    /// <summary>
    /// The Saved Queries entry this tab was last saved to, or null if it has
    /// never been saved to the list. This is what makes a second Save an
    /// overwrite instead of a duplicate: without it every save minted a fresh
    /// <see cref="Guid"/> and the list filled up with copies of one query
    /// under the same name. It rides the workspace snapshot, so the link
    /// survives a restart the way <see cref="FilePath"/> does.
    /// </summary>
    [ObservableProperty]
    private Guid? _savedQueryId;

    [ObservableProperty]
    private ExplainNodeViewModel? _explainRoot;

    /// <summary>Named plan problems from <see cref="PlanAnalyzer"/> — the warnings strip above the plan.</summary>
    [ObservableProperty]
    private IReadOnlyList<PlanWarningViewModel> _planWarnings = [];

    [ObservableProperty]
    private string? _explainSummary;

    /// <summary>The plan rendered in `EXPLAIN (FORMAT TEXT)` layout — the plan pane's default view.</summary>
    [ObservableProperty]
    private string? _explainText;

    /// <summary>
    /// The raw `FORMAT JSON` plan payload behind the current plan, kept so it can be
    /// copied/exported verbatim into external tools (pev2, depesz). Null for a plan
    /// imported from text (no JSON to hand out) or when no plan is showing.
    /// </summary>
    [ObservableProperty]
    private string? _planJson;

    /// <summary>Drives the "Copy/Save as JSON" plan-export actions — hidden when there's no JSON (a text import).</summary>
    public bool HasPlanJson => PlanJson is not null;

    /// <summary>
    /// The plan on screen and how it was measured, for Query Lab (see <see cref="PlanCapture"/>);
    /// null when no plan is showing.
    /// </summary>
    [ObservableProperty]
    private PlanCapture? _planCapture;

    partial void OnPlanJsonChanged(string? value) => OnPropertyChanged(nameof(HasPlanJson));

    /// <summary>Which metric the plan tree's heat bar is scaled by (pev2-style re-color toggle).</summary>
    [ObservableProperty]
    private PlanMetric _planMetric = PlanMetric.SelfTime;

    /// <summary>True when the plan carries ANALYZE timing — gates the Time/Buffers metric toggles.</summary>
    [ObservableProperty]
    private bool _planHasTiming;

    /// <summary>True when the plan carries BUFFERS data — gates the Buffers metric toggle.</summary>
    [ObservableProperty]
    private bool _planHasBuffers;

    public bool IsMetricSelfTime => PlanMetric == PlanMetric.SelfTime;
    public bool IsMetricRows => PlanMetric == PlanMetric.Rows;
    public bool IsMetricCost => PlanMetric == PlanMetric.Cost;
    public bool IsMetricBuffers => PlanMetric == PlanMetric.Buffers;

    partial void OnPlanMetricChanged(PlanMetric value)
    {
        OnPropertyChanged(nameof(IsMetricSelfTime));
        OnPropertyChanged(nameof(IsMetricRows));
        OnPropertyChanged(nameof(IsMetricCost));
        OnPropertyChanged(nameof(IsMetricBuffers));
        ExplainRoot?.ApplyMetric(value);
    }

    /// <summary>Re-scales the plan tree's bars by <paramref name="metric"/> (the header's segmented toggle).</summary>
    [RelayCommand]
    private void SetPlanMetric(PlanMetric metric) => PlanMetric = metric;

    /// <summary>Plan pane mode: true = text layout (default), false = the graphical tree.</summary>
    [ObservableProperty]
    private bool _isPlanTextView = true;

    [ObservableProperty]
    private bool _isShowingPlan;

    public bool IsEditable => EditContext is { PrimaryKeyColumns.Count: > 0 };

    /// <summary>
    /// True when the results grid has nothing to show and isn't mid-run or displaying a plan — drives the
    /// empty-state hint ("Run a query"). Recomputed from the <see cref="Rows"/>, <see cref="IsShowingPlan"/>,
    /// and <see cref="IsRunning"/> change hooks.
    /// </summary>
    public bool HasNoResults => Rows.Count == 0 && !IsShowingPlan && !IsRunning && ResultSections.Count == 0;

    /// <summary>Single-root wrapper so the plan tree's TreeView can bind an IEnumerable ItemsSource to one node.</summary>
    public IReadOnlyList<ExplainNodeViewModel> ExplainRoots => ExplainRoot is null ? [] : [ExplainRoot];

    partial void OnExplainRootChanged(ExplainNodeViewModel? value) => OnPropertyChanged(nameof(ExplainRoots));

    /// <summary>Drives the warnings strip's visibility — hidden entirely when a plan has no findings.</summary>
    public bool HasPlanWarnings => PlanWarnings.Count > 0;

    partial void OnPlanWarningsChanged(IReadOnlyList<PlanWarningViewModel> value) => OnPropertyChanged(nameof(HasPlanWarnings));

    /// <summary>
    /// One entry per statement when the editor holds a multi-statement script;
    /// empty for a single statement. Selecting an entry re-points the shared grid
    /// and status bar at that statement's result (see <see cref="OnSelectedSectionChanged"/>).
    /// </summary>
    /// <summary>
    /// One section per statement of a script run, added in batches
    /// (<see cref="RangeObservableCollection{T}.AddRange"/>): a seed script of
    /// ten thousand INSERTs used to post one dispatcher round trip per statement.
    /// </summary>
    public RangeObservableCollection<ScriptResultViewModel> ResultSections { get; } = [];

    [ObservableProperty]
    private ScriptResultViewModel? _selectedSection;

    /// <summary>True once a run produced more than one statement result — drives the section strip.</summary>
    public bool IsScriptResult => ResultSections.Count > 1;

    /// <summary>
    /// The result's column names. Filled with <see cref="RangeObservableCollection{T}.ReplaceAll"/>,
    /// never an <c>Add</c> per column: the grid rebuilds its columns on every change.
    /// </summary>
    public RangeObservableCollection<string> ColumnNames { get; } = [];

    /// <summary>"showing 300 of 5,000 columns" when the grid builds fewer columns than the result has; null otherwise.</summary>
    public string? ColumnCapText => ColumnNames.Count > MaxGridColumns
        ? Strings.Results_ColumnCap(MaxGridColumns.ToString("N0"), ColumnNames.Count.ToString("N0"))
        : null;

    /// <summary>What the status bar's warning segment shows: the row or byte cap, the column cap, or both.</summary>
    public string? CapStatusText => (CapText, ColumnCapText) switch
    {
        (null, null) => null,
        ({ } rows, null) => rows,
        (null, { } columns) => columns,
        ({ } rows, { } columns) => $"{rows} · {columns}",
    };

    partial void OnCapTextChanged(string? value) => OnPropertyChanged(nameof(CapStatusText));

    /// <summary>The status-bar text for a result a cap cut short.</summary>
    public static string? CapTextFor(ResultCap cap) => cap switch
    {
        ResultCap.None => null,
        ResultCap.Rows => Strings.Results_CapRows(MaxDisplayRows.ToString("N0")),
        ResultCap.Bytes => Strings.Results_CapBytes((MaxDisplayBytes / (1024 * 1024)).ToString("N0")),
        _ => Strings.Results_CapScript(MaxDisplayRows.ToString("N0"), (MaxDisplayBytes / (1024 * 1024)).ToString("N0")),
    };

    /// <summary>
    /// Adds each batch's rows to <paramref name="into"/> until <paramref name="budget"/>
    /// refuses one, then stops enumerating, which makes the engine cancel the rest of
    /// the query rather than drain it (<c>QueryEngine.StreamBatches</c>). Returns which
    /// limit stopped it, or <see cref="ResultCap.None"/> for a result read to the end.
    /// <paramref name="afterBatch"/> runs after each batch's rows are in, the last
    /// (partial) one included. Public for the tests, which feed it batches from memory.
    /// </summary>
    public static async Task<ResultCap> CollectRowsAsync(
        IAsyncEnumerable<RowBatch> batches,
        List<object?[]> into,
        ResultBudget budget,
        Func<Task> afterBatch,
        CancellationToken ct)
    {
        await foreach (var batch in batches.WithCancellation(ct))
        {
            var exhausted = false;
            foreach (var row in batch.Rows)
            {
                if (!budget.TryTake(ResultBudget.EstimateRow(row)))
                {
                    exhausted = true;
                    break;
                }

                into.Add(row);
            }

            await afterBatch();
            if (exhausted)
            {
                return budget.Exhausted;
            }
        }

        return ResultCap.None;
    }

    /// <summary>
    /// Results-grid column widths the user dragged, by column name — the tab's
    /// memory of its own layout, written and read by <c>ResultsGridPanel</c>
    /// (the grid itself is window-central and rebuilds its columns from scratch
    /// on every re-run, page turn, EditContext arrival and tab switch, so
    /// without this a drag would be undone by the next of those).
    ///
    /// Keyed by name rather than position and deliberately never cleared: a
    /// re-run of the same query, a page turn, or a browse whose columns arrive
    /// twice all have to match, and a later query that happens to share a
    /// column name inheriting its width is the same answer the user already
    /// gave for that column. Widths are view state and stay out of the
    /// workspace snapshot.
    /// </summary>
    public Dictionary<string, double> ColumnWidths { get; } = [];

    /// <summary>
    /// The Postgres type name of result column <paramref name="index"/> (as the
    /// wire protocol reports it — "jsonb", "integer[]", "timestamp with time
    /// zone", …), or null when out of range. Available for every result set, not
    /// just editable ones, so the grid can show a type-family icon per column.
    /// </summary>
    public string? ColumnTypeName(int index) =>
        index >= 0 && index < _columns.Count ? _columns[index].DataTypeName : null;

    // Every column's wire type, beside ColumnNames, for the exporter: it is
    // what tells a multirange from an array of ranges.
    private string?[] ColumnTypes() => [.. ColumnNames.Select((_, i) => ColumnTypeName(i))];

    /// <summary>
    /// The grid's rows. Replaced wholesale (a fresh list instance) rather than
    /// mutated in bulk: the DataGrid's CollectionChanged handling costs
    /// ~200 µs per row whether the change arrives as per-item Adds, a range
    /// Add, or a Reset (~20 s for a capped 100k result, measured), while
    /// assigning a pre-populated ItemsSource costs ~10 ms because
    /// virtualization only ever realizes a viewport. The view watches this
    /// property and re-points DataGrid.ItemsSource at the new instance.
    /// Single-item mutations (inline cell edits) still notify normally and
    /// stay cheap.
    /// </summary>
    [ObservableProperty]
    private AvaloniaList<object?[]> _rows = [];

    /// <summary>
    /// The rewritten SQL a one-click fix would apply after a query fails on an
    /// unquoted identifier that resolves to a case-differing catalog name; null
    /// when there's no safe fix to offer. Drives the status-bar "Fix" affordance.
    /// </summary>
    [ObservableProperty]
    private string? _fixSuggestionSql;

    /// <summary>Human-readable summary of the pending fix (e.g. <c>Did you mean "games"."Spells"?</c>).</summary>
    [ObservableProperty]
    private string? _fixSuggestionText;

    /// <summary>Raised once per <see cref="RunAsync"/> completion (success, command, error, or cancellation) so a history tracker can record it without RunAsync knowing about persistence.</summary>
    public event Action<QueryHistoryEntry>? Executed;

    /// <summary>
    /// Safe mode's staging area for this tab: grid edits, deletes, and Add-row
    /// inserts held locally until committed as one transaction or discarded.
    /// Null until the first change is staged; always bound to a single table
    /// (the edit context it was created from).
    /// </summary>
    [ObservableProperty]
    private PendingChangeSet? _pendingChanges;

    /// <summary>Status-bar summary of the staged set ("3 staged changes · public.orders"); null when nothing is staged.</summary>
    [ObservableProperty]
    private string? _pendingChangesText;

    public bool HasPendingChanges => PendingChanges is { IsEmpty: false };

    /// <summary>
    /// True when grid changes should be staged rather than executed: safe mode
    /// is on, or staged changes already exist — once a set is open, later
    /// changes keep staging even if the toggle flips, since mixing immediate
    /// and staged writes would apply the user's changes out of order.
    /// </summary>
    public bool ShouldStageChanges => (_safeMode?.Invoke() ?? false) || HasPendingChanges;

    // Live "is safe mode on?" probe supplied by the owner (MainViewModel), so
    // every tab follows the one app-wide toggle without per-tab plumbing.
    private readonly Func<bool>? _safeMode;

    // Resolves a result set's source-table metadata after a run, so hand-typed
    // SELECTs get inline editing too (see TryEnableEditingForQueryAsync). Null
    // in contexts that don't wire it up — editing then only exists in browse mode.
    private readonly SchemaService? _schemaService;

    // Why the connection can't write, or null when it can: a read-only profile,
    // a read-only role, or a standby. Supplied by the owner, which asks the
    // server once per connection. The grid offers no editing then; the server
    // would refuse every commit anyway, after the user had staged the edits.
    private readonly Func<string?>? _connectionReadOnlyHint;

    public QueryViewModel(
        QueryEngine engine,
        ExplainService explainService,
        Func<CancellationToken, Task<IdentifierReconciler?>>? reconcilerFactory = null,
        Func<bool>? safeMode = null,
        SchemaService? schemaService = null,
        Func<bool>? showFilterBar = null,
        Func<string?>? connectionReadOnlyHint = null)
    {
        _engine = engine;
        _explainService = explainService;
        _reconcilerFactory = reconcilerFactory;
        _safeMode = safeMode;
        _schemaService = schemaService;
        _showFilterBar = showFilterBar;
        _connectionReadOnlyHint = connectionReadOnlyHint;
        _lastRunSql = Sql;
        RowDetail = new RowDetailViewModel(this);
        UpdateTabTitle();
        Localizer.WhenChanged(this, static tab => tab.OnLanguageChanged());
    }

    // What the tab composes from the string table is read again after a language change.
    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(DirtyHint));
        OnPropertyChanged(nameof(ColumnCapText));
        OnPropertyChanged(nameof(CapStatusText));
        UpdateTabTitle();

        // The plan's warnings strip and header line are written from the plan, so they
        // are written again rather than left in the language they were shown in.
        _describePlan?.Invoke();
    }

    /// <summary>This tab's row-detail sidebar state: the selected row as a name/value form.</summary>
    public RowDetailViewModel RowDetail { get; }

    private bool CanRun() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        // "Run" (button, Ctrl+Enter, F5) executes just the highlighted SQL when
        // the editor has a selection — so running one statement out of several
        // is a matter of selecting it — and the whole buffer otherwise. A
        // selection run doesn't touch the tab's dirty flag: only part ran.
        if (!string.IsNullOrWhiteSpace(SelectedSql))
        {
            await RunCoreAsync(SelectedSql, trackAsFullRun: false, SelectedSqlOffset);
            return;
        }

        // A browse tab whose page query was edited by hand (Browse dropped on
        // the first keystroke, see OnSqlChanged) and still has the browse shape
        // — same table, SELECT *, a WHERE, a LIMIT — stays a browse tab: its
        // WHERE comes back as filter chips. The text the user typed is what
        // runs, unchanged; only a later explicit chip/page/sort action composes
        // the page query again.
        if (Browse is null && _browsedTable is null && _restoredBrowseTable is { } restored)
        {
            await LoadRestoredBrowseTableAsync(restored.Schema, restored.Name);
        }

        var shape = Browse is null && _browsedTable is { } table
            ? BrowseSqlParser.TryParse(Sql, table.Schema, table.Name, table.Columns)
            : null;

        await RunCoreAsync(Sql, trackAsFullRun: true, documentOffset: 0);

        if (shape is null && Browse is null)
        {
            // The whole buffer ran and it isn't a browse page query: the chips
            // and paging it was showing no longer describe anything.
            ShownBrowse = null;
        }

        if (shape is null || _browsedTable is not { } browsed || HasError || Browse is not null)
        {
            return;
        }

        if (!EditableResultDetector.ReadsOnlyTable(_columns, _browsedTableOid))
        {
            // The text has the browse shape but the rows didn't come from the
            // browsed table: `FROM orders` in a tab browsing sales.orders
            // resolves along search_path, and may find public.orders. Resuming
            // browse mode here used to hand out an edit context for sales.orders
            // over public.orders' rows, so an inline edit updated sales.orders
            // by the other table's keys (security audit 2026-09, finding 14).
            // It is an ordinary query, and a read-only one: whoever edits these
            // rows believes they are editing the table this tab browsed.
            ShownBrowse = null;
            EditContext = null;
            ReadOnlyHint = OtherTableHint(browsed.Schema, browsed.Name);
            Status = Strings.Results_OtherTableStatus($"{browsed.Schema}.{browsed.Name}");
            return;
        }

        _applyingBrowseSql = true;
        Browse = TableBrowseViewModel.FromParsed(browsed.Schema, browsed.Name, browsed.Columns, shape, Rows.Count, RunBrowseSqlAsync);
        Browse.AlwaysShowBar = _showFilterBar?.Invoke() ?? false;
        _applyingBrowseSql = false;
        EstablishBrowseEditContext();
    }

    // Completes "Results are read-only: …" for rows loaded before writes were
    // allowed in a production window.
    public static string WritesAllowedRerunHint => Strings.Results_WritesAllowedHint;

    // Completes "Results are read-only: …" for a browse-shaped query whose rows
    // came from somewhere other than the browsed table (or from a table nobody
    // could confirm was it).
    private static string OtherTableHint(string schema, string name) =>
        Strings.Results_OtherTableHint($"{schema}.{name}");

    // The browsed table's pg_class OID, 0 while unknown. Learned from the
    // browse page's own result (its composed query names the table in full,
    // so the OID its columns carry is the table's) or, for a tab restored from
    // the workspace, looked up by exact name. Only a result whose every column
    // carries this OID resumes browse mode or gets the browse edit context.
    private uint _browsedTableOid;

    // The table this tab was opened to browse, kept after a hand edit ends
    // browse mode so a run of an edited page query can resume it. Null for a
    // tab that never browsed.
    private (string Schema, string Name, IReadOnlyList<ColumnDetail> Columns)? _browsedTable;

    // A browsed table named by the workspace snapshot, whose columns haven't
    // been read yet: they are fetched on the tab's first run, not at restore,
    // so reopening a session costs no catalog round-trip per tab.
    private (string Schema, string Name)? _restoredBrowseTable;

    /// <summary>
    /// The table this tab browses (or browsed before a hand edit, or was
    /// restored as browsing), for the workspace snapshot; null for any other tab.
    /// </summary>
    public (string Schema, string Name)? BrowsedTableName =>
        _browsedTable is { } table ? (table.Schema, table.Name) : _restoredBrowseTable;

    /// <summary>
    /// Marks a workspace-restored tab as browsing <paramref name="schema"/>.<paramref name="name"/>:
    /// its first run of a browse-shaped query resumes browse mode, chips and all.
    /// Nothing is fetched or run here.
    /// </summary>
    public void RestoreBrowsedTable(string schema, string name) => _restoredBrowseTable = (schema, name);

    // Reads the restored table's columns so the run about to happen can be
    // recognised as its page query. Best-effort: a table dropped since the
    // snapshot, or a failed lookup, leaves the tab an ordinary query tab.
    private async Task LoadRestoredBrowseTableAsync(string schema, string name)
    {
        _restoredBrowseTable = null;
        if (_schemaService is null)
        {
            return;
        }

        try
        {
            var columns = await _schemaService.GetColumnsAsync(schema, name, CancellationToken.None);
            if (columns.Count > 0)
            {
                RememberBrowsedTable(schema, name, columns);

                // No page of this table has run in this session, so its OID
                // comes from the catalog, by exact name: a query naming it bare
                // must still prove its rows came from this table.
                _browsedTableOid = await _schemaService.GetRelationOidAsync(schema, name, CancellationToken.None) ?? 0;
            }
        }
        catch
        {
            // Not fatal to the run: the query still runs, just as a plain query.
        }
    }

    // Everything browse mode needs to know about its table, set in one place
    // for a fresh browse and for a resumed one alike.
    private void RememberBrowsedTable(string schema, string name, IReadOnlyList<ColumnDetail> columns)
    {
        _browseColumns = columns;
        _browsePkColumns = columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();
        _browsedTable = (schema, name, columns);
        _browsedTableOid = 0;
    }

    // The status bar's "always show the filter bar" preference, read when a
    // browse view model is created (MainViewModel pushes later changes).
    private readonly Func<bool>? _showFilterBar;

    /// <summary>
    /// Runs a single statement in isolation - e.g. the one the caret sits in,
    /// for <c>Shift</c>+<c>Enter</c> "smart execution" - without touching
    /// <see cref="Sql"/>, the dirty flag, or the multi-statement script/section
    /// machinery. The tab's on-screen script is left exactly as it was; only
    /// the grid and status bar reflect this one statement's outcome. A no-op
    /// while a run is already in flight, same as <see cref="RunCommand"/>.
    /// </summary>
    /// <param name="statementSql">The statement to run.</param>
    /// <param name="documentOffset">
    /// Where <paramref name="statementSql"/> starts in the editor's text, so a failure
    /// can be marked there; null when it isn't the editor's text.
    /// </param>
    public Task RunStatementAsync(string statementSql, int? documentOffset = null) =>
        CanRun() ? RunCoreAsync(statementSql, trackAsFullRun: false, documentOffset) : Task.CompletedTask;

    // documentOffset: where executedSql starts in Sql (0 for the whole buffer, the
    // selection's start for a selection), or null when it is not the editor's text.
    // Only used to place the error marker.
    private async Task RunCoreAsync(string executedSql, bool trackAsFullRun, int? documentOffset = null)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        if (trackAsFullRun)
        {
            // The "last run" baseline always advances, whether or not this tab
            // is file-backed — OnSqlChanged only consults it for scratch tabs,
            // but keeping it current means a file tab that later loses its
            // file association (rare) still gets a sane baseline.
            _lastRunSql = executedSql;

            // Running a scratch tab clears its dirty flag: the on-screen SQL is
            // now what produced the result. Running a FILE-BACKED tab does NOT
            // save it to disk, so its dirty dot (disk-divergence) must survive
            // the run — only Save/MarkSaved clears it.
            if (FilePath is null)
            {
                IsDirty = false;
            }
        }

        IsRunning = true;
        Status = Strings.Results_StatusRunning;
        HasError = false;
        ErrorMarker = null;
        _runDocumentOffset = documentOffset;
        FixSuggestionSql = null;
        FixSuggestionText = null;
        RowCountText = null;
        TimingText = null;
        CapText = null;
        IsShowingPlan = false;
        SetColumnNames([]);
        Rows = [];
        _columns = [];
        _resultSql = null;
        SelectedSection = null;
        ResultSections.Clear();
        NotifyScriptResultChanged();

        // The incoming result replaces the grid, so any edit mapping from the
        // previous result is stale (a selection/caret-statement run reaches here
        // with Sql untouched, so OnSqlChanged alone doesn't cover this). The
        // single-statement path re-establishes it below when the new result maps
        // onto a table; browse re-establishes it itself after the page loads.
        EditContext = null;
        ReadOnlyHint = null;

        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Split off the multi-statement script path. A single statement keeps the
            // streaming/editing/browse path below untouched; only a genuine script
            // (two or more statements) runs on one shared connection with per-statement
            // result sections. Applies to whatever is being run — the whole buffer or
            // just a selection; a lone statement (RunStatementAsync) splits to one and
            // falls through to the path below unchanged.
            var statements = SqlScriptSplitter.Split(executedSql);
            if (statements.Count > 1)
            {
                await RunScriptAsync(executedSql, documentOffset, statements, stopwatch, ct);
                if (HasError)
                {
                    await TryOfferFixAsync(executedSql);
                }

                Executed?.Invoke(new QueryHistoryEntry(executedSql, DateTimeOffset.UtcNow, stopwatch.Elapsed.TotalMilliseconds, StatusSummary()));
                return;
            }

            // Ask for one row past the cap: receiving it proves the result was
            // actually cut short, so an exactly-at-the-cap result isn't
            // mislabeled as truncated.
            //
            // The statement goes out trimmed, as each script statement does: then a
            // server error's position counts from a known offset in the editor
            // (SqlErrorLocation.MapInScript), whatever Npgsql would have made of
            // leading whitespace or a trailing semicolon.
            var sent = statements.Count == 1 ? statements[0] : executedSql;
            var result = await _engine.ExecuteAsync(sent, ct, MaxDisplayRows + 1, maxBytes: MaxDisplayBytes);
            if (result is ResultSet or MaterializedResultSet)
            {
                _resultSql = executedSql;
            }

            switch (result)
            {
                case ResultSet resultSet:
                    _columns = resultSet.Columns;
                    SetColumnNames(resultSet.Columns.Select(c => c.Name));

                    var allRows = new List<object?[]>();
                    var firstByteMs = -1L;
                    var cap = ResultCap.None;

                    // Read and materialize batches on a background thread. NpgsqlDataReader.ReadAsync
                    // frequently completes synchronously once data is already buffered, so consuming
                    // the async enumerable directly on the UI thread lets `await foreach` run many
                    // batches back-to-back without ever yielding — a big unbounded result set freezes
                    // the UI and makes Cancel unresponsive until the whole query finishes.
                    //
                    // The grid gets at most two row deliveries: the first batch immediately (the
                    // "first screenful renders before the query finishes" promise), and the full
                    // list swapped in at the end, when it is longer (see the Rows doc comment for
                    // why bulk mutation of a bound collection is ruinously slow). In between, only
                    // the status line ticks — appended rows would land below the fold anyway.
                    try
                    {
                        await Task.Run(async () =>
                        {
                            var firstScreenShown = false;
                            var lastStatusMs = 0L;

                            // The engine streams at most MaxDisplayRows + 1 rows; the
                            // budget holds MaxDisplayRows, so the sentinel row past the
                            // cap is refused (ResultCap.Rows), as is the first row that
                            // would take the estimate past MaxDisplayBytes.
                            var budget = new ResultBudget(MaxDisplayRows, MaxDisplayBytes);
                            cap = await CollectRowsAsync(resultSet.Batches, allRows, budget, async () =>
                            {
                                if (firstByteMs < 0)
                                {
                                    firstByteMs = stopwatch.ElapsedMilliseconds;
                                }

                                var rowText = RowLabel(allRows.Count);
                                var timeText = Strings.Results_TimingFirstByte(resultSet.Elapsed.TotalMilliseconds.ToString("F0"), firstByteMs);

                                if (!firstScreenShown)
                                {
                                    firstScreenShown = true;
                                    var firstScreen = new AvaloniaList<object?[]>(allRows);
                                    await Dispatcher.UIThread.InvokeAsync(() =>
                                    {
                                        Rows = firstScreen;
                                        RowCountText = rowText;
                                        TimingText = timeText;
                                    });
                                }
                                else if (stopwatch.ElapsedMilliseconds - lastStatusMs >= 100)
                                {
                                    lastStatusMs = stopwatch.ElapsedMilliseconds;
                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        RowCountText = rowText;
                                        TimingText = timeText;
                                    });
                                }
                            }, ct);
                        }, ct);
                    }
                    finally
                    {
                        // Runs on the UI thread (the awaiter resumed here) for
                        // success, cancellation, and failure alike, so whatever
                        // was streamed is always what the grid shows. A result that
                        // fit in the first batch (every browse page) is there already:
                        // swapping in an equal list built every cell on screen again.
                        if (allRows.Count == 0 || Rows.Count != allRows.Count)
                        {
                            Rows = new AvaloniaList<object?[]>(allRows);
                        }
                    }

                    Status = Strings.Results_StatusDone;
                    RowCountText = RowLabel(allRows.Count);
                    TimingText = Strings.Results_TimingFirstByte(stopwatch.Elapsed.TotalMilliseconds.ToString("F0"), firstByteMs);
                    CapText = CapTextFor(cap);
                    ReapplyPendingEditsToGrid();
                    break;

                case MaterializedResultSet materialized:
                    // Fully-materialized result of a statement run inside a
                    // transaction (see QueryEngine): no streaming, the rows are
                    // already in memory. Mirror the streaming path's cap handling.
                    _columns = materialized.Columns;
                    SetColumnNames(materialized.Columns.Select(c => c.Name));

                    var overCap = materialized.Truncated || materialized.Rows.Count > MaxDisplayRows;
                    var shown = overCap
                        ? materialized.Rows.Take(MaxDisplayRows).ToList()
                        : materialized.Rows;

                    Rows = new AvaloniaList<object?[]>(shown);
                    Status = Strings.Results_StatusDone;
                    RowCountText = RowLabel(shown.Count);
                    TimingText = Strings.Results_TimingMs(materialized.Elapsed.TotalMilliseconds.ToString("F0"));
                    CapText = overCap
                        ? CapTextFor(materialized.CappedBy == ResultCap.None ? ResultCap.Rows : materialized.CappedBy)
                        : null;
                    ReapplyPendingEditsToGrid();
                    break;

                case CommandResult commandResult:
                    Status = commandResult.CommandTag;
                    RowCountText = Strings.Results_RowsAffected(RowLabel(commandResult.RowsAffected));
                    TimingText = Strings.Results_TimingMs(commandResult.Elapsed.TotalMilliseconds.ToString("F0"));
                    break;

                case QueryError error:
                    Status = ErrorStatus(error, MarkError(executedSql, statementIndex: 0, error.Position));
                    HasError = true;
                    await TryOfferFixAsync(executedSql);
                    break;
            }

            // A hand-written EXPLAIN gets the plan views, not a grid of QUERY PLAN
            // text rows — the same tree/heat/warnings the Explain command produces.
            if (result is ResultSet or MaterializedResultSet
                && TryParsePlanOutput(executedSql, ColumnNames, Rows) is { } plan)
            {
                ShowRunPlan(executedSql, plan);
            }
            // A hand-typed statement whose columns map cleanly onto one table
            // gets the same inline editing browse mode has. Browse pages skip
            // this — RunBrowseSqlAsync re-establishes their context itself, from
            // metadata it already holds.
            else if (result is ResultSet or MaterializedResultSet && Browse is null)
            {
                await TryEnableEditingForQueryAsync(executedSql, ct);
            }

            Executed?.Invoke(new QueryHistoryEntry(executedSql, DateTimeOffset.UtcNow, stopwatch.Elapsed.TotalMilliseconds, StatusSummary()));
        }
        catch (OperationCanceledException)
        {
            Status = Strings.Results_StatusCancelled;
            Executed?.Invoke(new QueryHistoryEntry(executedSql, DateTimeOffset.UtcNow, stopwatch.Elapsed.TotalMilliseconds, StatusSummary()));
        }
        catch (Exception ex)
        {
            // A mid-stream failure the engine couldn't turn into a QueryError
            // (e.g. a dropped connection surfacing while the batches enumerate on
            // the background thread). Surface it in the status bar instead of
            // letting it escape the command and crash the app.
            Status = Strings.Results_StatusError(ex.Message);
            HasError = true;
            Executed?.Invoke(new QueryHistoryEntry(executedSql, DateTimeOffset.UtcNow, stopwatch.Elapsed.TotalMilliseconds, StatusSummary()));
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    // Runs each statement of a script sequentially on one shared connection,
    // adding a selectable result section per statement as it lands. The engine
    // enumeration runs on a background thread (ReadAsync often completes
    // synchronously, so consuming it on the UI thread would freeze it and make
    // Cancel unresponsive). Sections reach the UI thread in batches: the loop
    // queues each one and posts a drain only when none is waiting, so a script
    // of ten thousand quick statements is a few dozen UI updates, not ten
    // thousand round trips each waited on.
    private async Task RunScriptAsync(string executedSql, int? documentOffset, IReadOnlyList<string> statements, Stopwatch stopwatch, CancellationToken ct)
    {
        var index = 0;
        var pending = new List<ScriptResultViewModel>();
        var drainPosted = false;

        void Drain()
        {
            ScriptResultViewModel[] batch;
            lock (pending)
            {
                batch = [.. pending];
                pending.Clear();
                drainPosted = false;
            }

            if (batch.Length == 0)
            {
                return;
            }

            ResultSections.AddRange(batch);
            // Show the first section the moment it arrives.
            SelectedSection ??= batch[0];
            NotifyScriptResultChanged();
        }

        try
        {
            await Task.Run(async () =>
            {
                // One budget for every section: a script of ten big SELECTs used to keep
                // ten results' worth of rows (audit finding 16).
                var budget = new ResultBudget(MaxDisplayRows, MaxDisplayBytes);
                await foreach (var result in _engine.ExecuteScriptAsync(statements, MaxDisplayRows, ct, budget).WithCancellation(ct))
                {
                    index++;
                    var section = ScriptResultViewModel.From(index, statements[index - 1], result, executedSql, documentOffset);

                    lock (pending)
                    {
                        pending.Add(section);
                        if (drainPosted)
                        {
                            continue;
                        }

                        drainPosted = true;
                    }

                    Dispatcher.UIThread.Post(Drain);
                }
            }, ct);
        }
        finally
        {
            // Back on the UI thread: whatever is still queued lands now, on success,
            // cancellation and failure alike (a drain posted meanwhile finds nothing).
            Drain();
        }

        // Surface a failure by jumping to the statement that failed, and let its
        // section (via OnSelectedSectionChanged) leave the real error message and
        // red status in the bar. On success, summarize the whole script instead.
        var firstError = ResultSections.FirstOrDefault(s => s.HasError);
        if (firstError is not null)
        {
            SelectedSection = firstError;
        }
        else
        {
            var count = ResultSections.Count;
            Status = Strings.Results_ScriptOk(count);
        }

        // The selected section fills the row-count segment; append the whole-script total here.
        TimingText = Strings.Results_TimingTotal(stopwatch.Elapsed.TotalMilliseconds.ToString("F0"));
    }

    // After a failed run, ask the catalog-backed reconciler whether the query's
    // unquoted identifiers map unambiguously to case-differing real names (the
    // classic "typed games.spells, the table is \"Spells\"" miss) and, if so,
    // stage a one-click fix. Best-effort: any failure just leaves no offer.
    private async Task TryOfferFixAsync(string executedSql)
    {
        if (_reconcilerFactory is null)
        {
            return;
        }

        try
        {
            var reconciler = await _reconcilerFactory(CancellationToken.None);
            if (reconciler is not null
                && reconciler.TryReconcile(executedSql, out var fixedSql, out var fixes)
                && fixes.Count > 0)
            {
                FixSuggestionSql = fixedSql;
                FixSuggestionText = fixes.Count == 1
                    ? Strings.Results_DidYouMean(fixes[0].Replacement)
                    : Strings.Results_QuoteIdentifiers(fixes.Count);
            }
        }
        catch
        {
            // No catalog snapshot (e.g. connection dropped): simply offer nothing.
        }
    }

    /// <summary>What a failure inside an explicit transaction adds to its error line.</summary>
    internal static string RolledBackSuffix => Strings.Results_ErrorRolledBack;

    /// <summary>
    /// A failed statement's status line: the message, then its location in the
    /// editor (" (line 3, column 15)", or ""), then the rolled-back note.
    /// </summary>
    internal static string ErrorStatus(QueryError error, string location = "") =>
        Strings.Results_ErrorStatus(error.Message, location, error.RolledBack ? RolledBackSuffix : "");

    // Where the current run's text starts in the document (see RunCoreAsync).
    private int? _runDocumentOffset;

    /// <summary>
    /// Places <see cref="ErrorMarker"/> for a server error at <paramref name="position"/>
    /// in statement <paramref name="statementIndex"/> of <paramref name="executedSql"/>,
    /// and returns the location to append to the error text (" (line 3, column 15)"),
    /// or "" when nothing is marked. Marks only when the executed text still sits at
    /// its offset in the tab: typed over during the run, or a section selected after
    /// an edit, it would point at the wrong place. One comparison and one line count
    /// per failed run, never per keystroke.
    /// </summary>
    private string MarkError(string executedSql, int statementIndex, int? position, int? documentOffset = null)
    {
        ErrorMarker = null;
        var offset = documentOffset ?? _runDocumentOffset;
        if (position is null || offset is not { } start
            || start < 0 || start + executedSql.Length > Sql.Length
            || !Sql.AsSpan(start, executedSql.Length).SequenceEqual(executedSql))
        {
            return "";
        }

        if (SqlErrorLocation.MapInScript(executedSql, start, statementIndex, position) is not { } span)
        {
            return "";
        }

        ErrorMarker = span;
        var (line, column) = SqlErrorLocation.LineColumn(Sql, span.Start);
        return Strings.Results_ErrorLocation(line, column);
    }

    /// <summary>
    /// Shows a failed run that never ran: the headless tests' entry point, as
    /// <see cref="SeedResult"/> is for rows. Takes the results the engine would have
    /// returned for <paramref name="executedSql"/> (one per statement it splits into)
    /// and applies them the way a run does: one statement sets the status line, more
    /// fill the script sections and select the first failure. Never called in production.
    /// </summary>
    public void SeedRunResults(string executedSql, int? documentOffset, IReadOnlyList<StatementResult> results)
    {
        ErrorMarker = null;
        _runDocumentOffset = documentOffset;
        SelectedSection = null;
        ResultSections.Clear();
        var statements = SqlScriptSplitter.Split(executedSql);
        if (statements.Count <= 1)
        {
            HasError = results[0] is QueryError;
            Status = results[0] is QueryError error
                ? ErrorStatus(error, MarkError(executedSql, 0, error.Position))
                : Strings.Results_StatusDone;
            return;
        }

        ResultSections.AddRange([.. results.Select((result, i) =>
            ScriptResultViewModel.From(i + 1, statements[i], result, executedSql, documentOffset))]);
        SelectedSection = ResultSections.FirstOrDefault(s => s.HasError) ?? ResultSections[0];
        NotifyScriptResultChanged();
    }

    private bool CanApplyFix() => FixSuggestionSql is not null && !IsRunning;

    /// <summary>Applies the staged identifier fix to the editor and re-runs the query.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyFix))]
    private async Task ApplyFixAsync()
    {
        if (FixSuggestionSql is not { } fixedSql)
        {
            return;
        }

        // Read the fix before assigning Sql — OnSqlChanged clears the suggestion.
        Sql = fixedSql;
        await RunCommand.ExecuteAsync(null);
    }

    partial void OnFixSuggestionSqlChanged(string? value) => ApplyFixCommand.NotifyCanExecuteChanged();

    private void SetColumnNames(IEnumerable<string> names)
    {
        // The rows on screen belong to the previous columns, and the caller assigns
        // the new ones next. Left in the grid, each of them got a cell for every
        // column being added, only to be thrown away a line later: half a second for
        // a 300-column result after another one (UI-thread audit, round 2).
        if (Rows.Count > 0)
        {
            Rows = [];
        }

        ColumnNames.ReplaceAll(names);
        OnPropertyChanged(nameof(ColumnCapText));
        OnPropertyChanged(nameof(CapStatusText));
    }

    // Selecting a script section re-points the shared grid and status-bar
    // segments at that statement's materialized result.
    partial void OnSelectedSectionChanged(ScriptResultViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        _columns = value.Columns;
        SetColumnNames(value.ColumnNames);

        Rows = value.Rows;
        Status = value.StatusText;
        HasError = value.HasError;
        // A failed section marks its own statement; any other section shows no marker.
        if (value.ErrorPosition is { } position && value.ExecutedSql is { } sectionScript)
        {
            // The location belongs to the message, ahead of a "transaction rolled back".
            var location = MarkError(sectionScript, value.Index - 1, position, value.DocumentOffset);
            Status = value.StatusText.EndsWith(RolledBackSuffix, StringComparison.Ordinal)
                ? value.StatusText[..^RolledBackSuffix.Length] + location + RolledBackSuffix
                : value.StatusText + location;
        }
        else
        {
            ErrorMarker = null;
        }

        RowCountText = value.RowCountText;
        TimingText = value.TimingText;
        CapText = value.CapText;

        // An EXPLAIN section shows its plan (tree, heat, warnings) instead of the raw
        // QUERY PLAN rows; every other section shows the grid. Selecting between them
        // switches the pane, and the plan header's ✕ still falls back to the rows.
        if (value.Plan is { } plan)
        {
            ShowRunPlan(value.Sql, plan);
        }
        else
        {
            IsShowingPlan = false;
        }

        // Script sections never get an edit context (statements share one
        // session; results are materialized snapshots) — say so, but only for
        // sections that actually show a grid someone might try to edit.
        ReadOnlyHint = value.Columns.Count > 0
            ? Strings.Results_HintScriptReadOnly
            : null;
    }

    /// <summary>
    /// Points the grid at a result set that was never run — the headless
    /// screenshot harness's entry point (tools/Screenshot), which has no server
    /// behind it. Sets exactly what the run path's <see cref="ResultSet"/> case
    /// sets: the columns (so the grid can build its per-column type icons), the
    /// rows, and the status-bar segments. Never called in production.
    /// <paramref name="executedSql"/> and <paramref name="capText"/> stand in for
    /// the statement that "produced" the rows and a cut-off result, which is what
    /// an export decides by.
    /// </summary>
    public void SeedResult(
        IReadOnlyList<ColumnInfo> columns,
        IReadOnlyList<object?[]> rows,
        string? status = null,
        string? rowCountText = null,
        string? timingText = null,
        string? executedSql = null,
        string? capText = null)
    {
        _resultSql = executedSql;
        CapText = capText;
        _columns = columns;
        SetColumnNames(columns.Select(c => c.Name));

        Rows = new AvaloniaList<object?[]>(rows);
        Status = status ?? Strings.Results_StatusDone;
        HasError = false;
        RowCountText = rowCountText ?? RowLabel(rows.Count);
        TimingText = timingText;
    }

    private void NotifyScriptResultChanged()
    {
        OnPropertyChanged(nameof(IsScriptResult));
        OnPropertyChanged(nameof(HasNoResults));
    }

    private static string RowLabel(long count) => Strings.Results_Rows(count, count.ToString("N0"));

    /// <summary>Flattens the segmented status back into one line for query-history entries.</summary>
    private string StatusSummary() =>
        string.Join(" · ", new[] { Status, RowCountText, TimingText, CapText }.Where(s => !string.IsNullOrEmpty(s)));

    private bool CanCancel() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ExplainAsync() => RunExplainAsync(analyze: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ExplainAnalyzeAsync() => RunExplainAsync(analyze: true);

    [RelayCommand]
    private void ShowResults() => IsShowingPlan = false;

    [RelayCommand]
    private void ShowPlanAsText() => IsPlanTextView = true;

    [RelayCommand]
    private void ShowPlanAsTree() => IsPlanTextView = false;

    // Sets the metric-toggle availability, picks the default metric (self time when the
    // plan was analyzed, else cost), and paints the initial heat. Shared by live and
    // imported plans so both light up the same way.
    private void ApplyPlanHeat(ExplainNodeViewModel root)
    {
        PlanHasTiming = root.HasTiming;
        PlanHasBuffers = root.HasAnyBuffers;
        PlanMetric = root.HasTiming ? PlanMetric.SelfTime : PlanMetric.Cost;
        root.ApplyMetric(PlanMetric); // explicit: OnPlanMetricChanged is a no-op when the value didn't change
    }

    /// <summary>
    /// Puts a parsed plan on screen — tree, text pane, heat, and warnings strip — for
    /// every source of one: the Explain commands, a hand-written EXPLAIN that was Run
    /// (see <see cref="TryParsePlanOutput"/>), and a pasted import. <paramref name="displayText"/>
    /// is what the text pane shows; <paramref name="summaryPrefix"/> leads the header line
    /// ("Imported plan"); <paramref name="leadingWarning"/> is pinned above the analyzer's
    /// findings (the rolled-back / ran-for-real note). Both are functions so the strip and
    /// the header line can be written again in another language.
    /// </summary>
    private void ShowPlan(
        ExplainResult result,
        string displayText,
        string? planJson,
        PlanCapture capture,
        Func<string>? summaryPrefix = null,
        Func<PlanWarning>? leadingWarning = null)
    {
        ShownImport = null;
        PlanCapture = capture;
        var root = ExplainNodeViewModel.ForPlan(result);
        ExplainRoot = root;
        ApplyPlanHeat(root);

        _describePlan = () =>
        {
            var warnings = new List<PlanWarningViewModel>();
            if (leadingWarning is not null)
            {
                warnings.Add(new PlanWarningViewModel(leadingWarning()));
            }

            warnings.AddRange(PlanAnalyzer.Condense(PlanAnalyzer.Analyze(result)).Select(w => new PlanWarningViewModel(w)));
            PlanWarnings = warnings;

            var planningFragment = result.PlanningTimeMs is { } planMs ? Strings.Results_PlanPlanning(planMs.ToString("F3")) : null;
            var executionFragment = result.ExecutionTimeMs is { } execMs ? Strings.Results_PlanExecution(execMs.ToString("F3")) : null;
            ExplainSummary = string.Join("   ", new[] { summaryPrefix?.Invoke(), planningFragment, executionFragment }.Where(f => f is not null));
        };
        _describePlan();

        ExplainText = displayText;
        PlanJson = planJson;
        IsShowingPlan = true;
    }

    /// <summary>Writes the plan's warnings strip and header line in the language now loaded; null with no plan shown yet.</summary>
    private Action? _describePlan;

    /// <summary>
    /// Shows a plan that was imported from pasted text rather than run against the DB
    /// (see <see cref="ExplainService.Import"/>) — same views, heat, and warnings strip
    /// as a live plan, no round-trip. <paramref name="displayText"/> is what the text
    /// pane shows (the canonical layout for a JSON import, the pasted text for a text
    /// import). Opened into its own tab by <see cref="MainViewModel.OpenImportedPlan"/>,
    /// so it never overwrites another tab's results.
    /// </summary>
    public void ShowImportedPlan(ImportedPlan plan)
    {
        ShowPlan(plan.Result, plan.DisplayText, plan.RawJson,
            new PlanCapture(plan.Result, plan.RawJson ?? plan.DisplayText, SavedPlanSource.Imported, null, null, HistoryText.Now()),
            summaryPrefix: static () => Strings.Results_PlanImported);
        ShownImport = plan;
        Status = Strings.Results_PlanImported;
    }

    /// <summary>
    /// Shows a plan saved in Query Lab, opened into its own tab. It rides the workspace
    /// snapshot like an import (<see cref="ShownImport"/>), and keeps what the save knew
    /// about how it was measured, so saving it again or comparing it says the same.
    /// </summary>
    public void ShowSavedPlan(SavedPlan saved, ImportedPlan plan)
    {
        ShowPlan(plan.Result, plan.DisplayText, plan.RawJson,
            new PlanCapture(plan.Result, plan.RawJson ?? plan.DisplayText, saved.Source, saved.Statement, saved.ServerVersion, saved.CapturedAt)
            {
                Saved = saved,
            },
            summaryPrefix: static () => Strings.Results_PlanSavedSummary);
        ShownImport = plan;
        Status = Strings.Results_PlanSavedStatus(saved.Name);
    }

    /// <summary>
    /// The imported plan this tab is showing, or null. An imported plan is the
    /// tab's content, not a run's result: there is no query behind it to run
    /// again, so the workspace snapshot and Reopen Closed Tab keep it the way
    /// they keep a tab's text. It lasts exactly as long as the plan is on
    /// screen — typing, a run and the plan header's ✕ all hide it, and after
    /// that the tab is whatever is being typed.
    /// </summary>
    public ImportedPlan? ShownImport { get; private set; }

    /// <summary>What the workspace snapshot keeps of this tab.</summary>
    public WorkspaceTab ToWorkspaceTab() =>
        new(Sql, TitleOverride, FilePath, SavedQueryId, BrowsedTableName?.Schema, BrowsedTableName?.Name,
            ImportedPlan: ShownImport is { } plan ? plan.RawJson ?? plan.DisplayText : null);

    /// <summary>
    /// Turns the output of a hand-written EXPLAIN — one typed into the editor and Run,
    /// rather than invoked through the Explain command — back into a plan tree, so it
    /// lands in the plan views instead of a grid of <c>QUERY PLAN</c> text rows. Reuses
    /// the paste-a-plan importer, so both formats it understands work: <c>FORMAT TEXT</c>
    /// (the default, arriving as one row per plan line) and <c>FORMAT JSON</c> (one row
    /// holding the whole payload, which also gives the plan's JSON export). Returns null
    /// for anything else — <c>FORMAT XML</c>/<c>YAML</c>, or a plan the best-effort text
    /// parser can't place — leaving the raw rows as the result. Shared with
    /// <see cref="ScriptResultViewModel"/>, which parses the same way per script section.
    /// </summary>
    internal static ImportedPlan? TryParsePlanOutput(
        string sql,
        IReadOnlyList<string> columnNames,
        IReadOnlyList<object?[]> rows)
    {
        if (columnNames.Count != 1 || rows.Count == 0 || !SqlStatementInspector.IsExplain(sql))
        {
            return null;
        }

        var text = string.Join('\n', rows.Select(row => row.Length > 0 ? row[0]?.ToString() : null));
        try
        {
            return ExplainService.Import(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Shows the plan a Run-executed EXPLAIN produced. The rows stay in the grid behind
    /// it (the plan header's ✕ switches back), and an <c>ANALYZE</c> of a write gets a
    /// note: unlike the Explain command, Run doesn't wrap it in a rolled-back
    /// transaction, so those changes really were applied.
    /// </summary>
    private void ShowRunPlan(string sql, ImportedPlan plan)
    {
        var analyzed = plan.Result.Root.ActualLoops is not null || plan.Result.ExecutionTimeMs is not null;
        var nodeType = plan.Result.Root.NodeType;
        Func<PlanWarning>? note = analyzed && SqlStatementInspector.IsDataModifying(SqlStatementInspector.StripExplain(sql))
            ? () => new PlanWarning(
                PlanWarningSeverity.Warning,
                Strings.Results_PlanRunWriteTitle,
                Strings.Results_PlanRunWriteDetail,
                nodeType,
                null)
            : null;

        ShowPlan(plan.Result, plan.DisplayText, plan.RawJson,
            new PlanCapture(plan.Result, plan.RawJson ?? plan.DisplayText, SavedPlanSource.Run,
                SqlStatementInspector.StripExplain(sql).Trim(), null, HistoryText.Now()),
            leadingWarning: note);
    }

    /// <summary>
    /// The statement the Explain commands actually explain. Mirrors <see cref="RunAsync"/>'s
    /// targeting — the selection when there is one, otherwise the statement the caret sits
    /// in — because <c>EXPLAIN</c> takes exactly one statement: handing it a whole script
    /// fails at the second one (a buffer starting with <c>SET work_mem = …;</c> errored with
    /// "syntax error at or near SET"). An already-EXPLAIN statement is unwrapped, since
    /// nesting two EXPLAINs is itself a syntax error.
    /// </summary>
    private string ExplainTarget()
    {
        var candidate = string.IsNullOrWhiteSpace(SelectedSql)
            ? SqlScriptSplitter.StatementAt(Sql, CaretOffset) ?? Sql
            : SelectedSql;

        // A selection may hold several statements, and EXPLAIN plans only the
        // first while the server runs them all (security audit 2026-09, finding
        // 3: an explain of `SELECT 1; CREATE TABLE …` created the table). The
        // service refuses that too; refusing here first keeps the message on
        // the status line rather than in an exception, and unwraps a
        // hand-written EXPLAIN only once the text is known to be one statement.
        return SqlStatementInspector.StripExplain(ExplainService.SingleStatement(candidate));
    }

    private async Task RunExplainAsync(bool analyze)
    {
        // Own a CTS so the Cancel button (enabled by IsRunning) actually cancels
        // the EXPLAIN, not just SELECTs.
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsRunning = true;
        Status = analyze ? Strings.Results_StatusRunningExplainAnalyze : Strings.Results_StatusRunningExplain;
        HasError = false;
        // An Explain sends "EXPLAIN ..." around text it may have cut out of the
        // editor, so its errors are not marked; a marker from the last run goes.
        ErrorMarker = null;
        // Hide any plan already on screen until this run yields a fresh one, so a
        // failed or cancelled re-run can't leave a stale plan beside the new error.
        IsShowingPlan = false;

        try
        {
            var target = ExplainTarget();
            var run = await _explainService.ExplainAsync(target, analyze, ct);
            var result = run.Result;

            // Reassure the user their data is intact: ANALYZE ran the write, but ExplainService
            // rolled it back. Leads the strip so it's the first thing seen for a write plan.
            var nodeType = result.Root.NodeType;
            Func<PlanWarning>? note = analyze && SqlStatementInspector.IsDataModifying(target)
                ? () => new PlanWarning(
                    PlanWarningSeverity.Info,
                    Strings.Results_PlanRolledBackTitle,
                    Strings.Results_PlanRolledBackDetail,
                    nodeType,
                    null)
                : null;

            ShowPlan(result, ExplainTextFormatter.Format(result), run.Json,
                new PlanCapture(result, run.Json, SavedPlanSource.Explain, target, run.ServerVersion, HistoryText.Now()),
                leadingWarning: note);
            Status = Strings.Results_StatusPlanReady;
        }
        catch (OperationCanceledException)
        {
            Status = Strings.Results_StatusCancelled;
        }
        catch (PostgresException ex)
        {
            Status = Strings.Results_StatusExplainFailed(ex.MessageText);
            HasError = true;
        }
        catch (Exception ex)
        {
            Status = Strings.Results_StatusExplainFailed(ex.Message);
            HasError = true;
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    partial void OnIsRunningChanged(bool value)
    {
        RunCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ExplainCommand.NotifyCanExecuteChanged();
        ExplainAnalyzeCommand.NotifyCanExecuteChanged();
        ApplyFixCommand.NotifyCanExecuteChanged();
        CommitPendingCommand.NotifyCanExecuteChanged();
        DiscardPendingCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasNoResults));

        if (value)
        {
            StartRunClock();
        }
        else
        {
            StopRunClock();
        }
    }

    // The live clock runs entirely on the UI thread: IsRunning flips on the UI
    // thread (before the first await, and again in the run's finally, which
    // resumes on the captured UI context), so timer create/start/stop are safe here.
    private void StartRunClock()
    {
        _runClock.Restart();
        RunningElapsedText = "0.0 s";

        _runClockTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _runClockTimer.Tick -= OnRunClockTick;
        _runClockTimer.Tick += OnRunClockTick;
        _runClockTimer.Start();
    }

    private void StopRunClock()
    {
        _runClockTimer?.Stop();
        _runClock.Stop();
        RunningElapsedText = null;
    }

    private void OnRunClockTick(object? sender, EventArgs e) =>
        RunningElapsedText = Strings.Results_ElapsedSeconds(_runClock.Elapsed.TotalSeconds.ToString("F1"));

    partial void OnRowsChanged(AvaloniaList<object?[]> value) => OnPropertyChanged(nameof(HasNoResults));

    partial void OnIsShowingPlanChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoResults));
        if (!value)
        {
            ShownImport = null;
            PlanCapture = null;
        }
    }

    partial void OnSqlChanged(string value)
    {
        // A manual edit invalidates both the inline-edit mapping and browse
        // mode; a programmatic browse-page compose keeps them.
        if (!_applyingBrowseSql)
        {
            EditContext = null;
            Browse = null;
        }

        // A stale "did you mean…?" offer no longer matches the edited text.
        FixSuggestionSql = null;
        FixSuggestionText = null;

        // The error marker points at text that just changed. Cleared on any edit,
        // not only one touching the marked token: simpler than tracking an anchor
        // across edits, and a marker can never point at the wrong place.
        ErrorMarker = null;

        // Any change to the buffer drops a stale selection: the view re-pushes
        // the live one on the next SelectionChanged. This also keeps programmatic
        // "set Sql, then RunCommand" callers (apply-fix, browse, import preview)
        // running the whole buffer they just set, not a leftover highlight.
        SelectedSql = null;
        SelectedSqlOffset = null;

        IsShowingPlan = false;
        // Two different dirty meanings share one flag/dot: a scratch tab (no
        // file) is dirty when edited since its last run; a file-backed tab is
        // dirty when it diverges from what's on disk, regardless of runs.
        IsDirty = FilePath is null
            ? !string.Equals(value, _lastRunSql, StringComparison.Ordinal)
            : !string.Equals(value, _lastSavedSql, StringComparison.Ordinal);
        UpdateTabTitle();
    }

    /// <summary>
    /// Associates this tab with a local <c>.sql</c> file whose content is
    /// <paramref name="diskContent"/> — used both when opening a file into a
    /// new tab and when reattaching a workspace-restored tab to its saved
    /// file association. Sets the dirty baseline to <paramref name="diskContent"/>
    /// but deliberately does NOT touch <see cref="Sql"/>: the caller decides
    /// what the buffer holds (freshly read disk content on open, or the
    /// restored workspace buffer on restore, whose divergence from disk this
    /// then honestly reflects via <see cref="IsDirty"/>).
    /// </summary>
    public void AttachFile(string path, string diskContent)
    {
        FilePath = path;
        _lastSavedSql = diskContent;
        TitleOverride = Path.GetFileName(path);
        IsDirty = !string.Equals(Sql, _lastSavedSql, StringComparison.Ordinal);
    }

    /// <summary>
    /// Records a successful write of the current buffer to <paramref name="path"/>
    /// — called by save/save-as after the file write succeeds. Clears the
    /// dirty flag (the buffer now matches disk) and renames the tab after the
    /// file, same as a fresh open.
    /// </summary>
    public void MarkSaved(string path)
    {
        FilePath = path;
        _lastSavedSql = Sql;
        IsDirty = false;
        TitleOverride = Path.GetFileName(path);
    }

    /// <summary>
    /// Records that this tab's buffer was written to the Saved Queries entry
    /// <paramref name="id"/> under <paramref name="name"/>. The name becomes a
    /// <see cref="TitleOverride"/> rather than a <see cref="DefaultTitle"/>
    /// because a person chose it, so it must survive later edits to the SQL.
    /// </summary>
    public void MarkSavedAsQuery(Guid id, string name)
    {
        SavedQueryId = id;
        TitleOverride = name;
    }

    partial void OnBrowseChanged(TableBrowseViewModel? value)
    {
        OnPropertyChanged(nameof(IsBrowsing));
        OnPropertyChanged(nameof(RowCountStatusText));
        OnPropertyChanged(nameof(IsBrowseEdited));
        if (value is not null)
        {
            ShownBrowse = value;
        }
    }

    /// <summary>
    /// The browse state the filter chips and the paging controls show. It
    /// outlives <see cref="Browse"/> across a hand edit: the first keystroke in
    /// the editor ends browse mode (so nothing can recompose over the edit),
    /// but tearing the chip line and the paging out of the layout on that
    /// keystroke made them appear and vanish as you typed, and the grid jump
    /// under them. So they stay, disabled (<see cref="IsBrowseEdited"/>), until
    /// the next run decides: an edited query that still has the browse shape
    /// brings browse mode back with its chips; any other query clears this.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBrowseEdited), nameof(ShowsBrowseChrome), nameof(RowCountStatusText))]
    private TableBrowseViewModel? _shownBrowse;

    /// <summary>True while the page query has been edited since it last ran as a browse page: the chips and paging are shown but stale.</summary>
    public bool IsBrowseEdited => Browse is null && ShownBrowse is not null;

    /// <summary>Drives the chip line's and the paging controls' visibility.</summary>
    public bool ShowsBrowseChrome => ShownBrowse is not null;

    /// <summary>
    /// Enters no-SQL browse mode for a table and loads its first page. Paging
    /// (status bar) and header-click sorting re-query the server from there;
    /// the composed SQL is visible in the editor, and editing it turns the tab
    /// into a plain query.
    /// </summary>
    public Task StartBrowseAsync(string schema, string name, IReadOnlyList<ColumnDetail> columns, string? initialFilter = null)
    {
        RememberBrowsedTable(schema, name, columns);
        Browse = new TableBrowseViewModel(schema, name, columns, RunBrowseSqlAsync)
        {
            AlwaysShowBar = _showFilterBar?.Invoke() ?? false,
        };
        if (!string.IsNullOrEmpty(initialFilter))
        {
            // A pre-seeded WHERE (e.g. following a foreign key to the referenced
            // row) — visible in the composed SQL the editor shows.
            Browse.FilterText = initialFilter;
        }

        return Browse.LoadAsync();
    }

    // Runs one composed browse page through the normal streaming/grid path,
    // then re-establishes inline editing for the browsed table (setting Sql
    // cleared it). Returns the displayed row count so paging can advance.
    private async Task<int> RunBrowseSqlAsync(string sql)
    {
        _applyingBrowseSql = true;
        Sql = sql;
        _applyingBrowseSql = false;

        await RunCommand.ExecuteAsync(null);

        // The composed page names its table in full, so the OID its columns
        // carry is the browsed table's: what a later hand-edited page query
        // has to match before it may resume browse mode.
        if (!HasError && EditableResultDetector.CheckSingleTable(_columns, out var oid) == EditBlocker.None)
        {
            _browsedTableOid = oid;
        }

        EstablishBrowseEditContext();
        return Rows.Count;
    }

    // Re-establishes inline editing for the browsed table after a page ran
    // (running cleared it), or says why there's none.
    /// <summary>
    /// Turns editing off on a result already on screen once the owner learns
    /// the connection can't write. The server's answer arrives a moment after
    /// the window opens, and a tab can have run in between.
    /// <paramref name="previousHint"/> is the connection's reason before this
    /// change: a result already read-only for that reason takes the new
    /// wording (a read-only profile the server turned out not to enforce must
    /// not keep saying "the server refuses writes").
    /// </summary>
    public void ApplyConnectionReadOnly(string? previousHint = null)
    {
        if (_connectionReadOnlyHint?.Invoke() is not { } readOnly)
        {
            // Writes were allowed (a production window, ROADMAP T3). The rows on
            // screen were loaded without an edit context, and finding one takes
            // the result's metadata, which the next run reads.
            if (previousHint is not null && ReadOnlyHint == previousHint)
            {
                ReadOnlyHint = WritesAllowedRerunHint;
            }

            return;
        }

        if (EditContext is not null)
        {
            EditContext = null;
            ReadOnlyHint = readOnly;
        }
        else if (previousHint is not null && ReadOnlyHint == previousHint)
        {
            ReadOnlyHint = readOnly;
        }
    }

    private void EstablishBrowseEditContext()
    {
        if (_connectionReadOnlyHint?.Invoke() is { } readOnly)
        {
            ReadOnlyHint = readOnly;
        }
        else if (!EditableResultDetector.ReadsOnlyTable(_columns, _browsedTableOid))
        {
            // No rows from the browsed table on screen (the page failed), or rows
            // from another one: an edit context names the browsed table, so it
            // is only handed out over that table's own rows.
            if (!HasError && _columns.Count > 0 && Browse is { } other)
            {
                ReadOnlyHint = OtherTableHint(other.Schema, other.Name);
            }
        }
        else if (_browsePkColumns is { Count: > 0 } pk && Browse is { } browse)
        {
            if (EditableResultDetector.FindUnreadableKey(_columns, pk) is { } unreadable)
            {
                // A key the client can only show as a placeholder can't be sent
                // back to target its row — say so rather than fail every edit.
                ReadOnlyHint = UnreadableKeyHint(null, unreadable);
            }
            else
            {
                EditContext = new EditableTableContext(browse.Schema, browse.Name, pk, _browseColumns);
            }
        }
        else if (Browse is { } pkless)
        {
            // Browsing a view or a table without a primary key: rows show fine
            // but can't be targeted for edits — say so instead of silently
            // ignoring edit gestures.
            ReadOnlyHint = Strings.Results_HintNoPrimaryKey($"{pkless.Schema}.{pkless.Name}");
        }
    }

    // A label set by the app replaces a scratch tab's number.
    partial void OnDefaultTitleChanged(string value)
    {
        _defaultTitleNumber = null;
        UpdateTabTitle();
    }

    private int? _defaultTitleNumber;

    /// <summary>The N of a scratch tab's default name ("Query N" in English), written in the language in use whenever it is shown; null for any other default. Set it after <see cref="DefaultTitle"/>, which clears it.</summary>
    public int? DefaultTitleNumber
    {
        get => _defaultTitleNumber;
        set
        {
            _defaultTitleNumber = value;
            UpdateTabTitle();
        }
    }

    partial void OnTitleOverrideChanged(string? value) => UpdateTabTitle();

    // A fixed override wins; otherwise name the tab after the first table the SQL
    // references, falling back to "Query N".
    private void UpdateTabTitle() => TabTitle = TitleOverride ?? DeriveTableName(Sql)
        ?? (_defaultTitleNumber is { } number ? Strings.Results_TabTitleNumbered(number) : DefaultTitle);

    // How much of the buffer the tab title is looked for in.
    private const int TitleScanLength = 64 * 1024;

    private static string? DeriveTableName(string sql)
    {
        // The head of the buffer only: this runs on every keystroke, and a long
        // script with no FROM/INTO near the top was scanned to its end each time.
        var match = TableReferenceRegex().Match(sql, 0, Math.Min(sql.Length, TitleScanLength));
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Groups[1].Value;
        // Keep just the table part of a schema-qualified name, and drop any quoting.
        var table = (raw.Contains('.') ? raw[(raw.LastIndexOf('.') + 1)..] : raw).Trim('"');
        return string.IsNullOrEmpty(table) ? null : table;
    }

    // First identifier after FROM/JOIN/UPDATE/INTO (covers SELECT, DELETE FROM, UPDATE, INSERT INTO);
    // captures an optionally-quoted, optionally schema-qualified name. Source-generated for AOT.
    [GeneratedRegex(@"\b(?:from|join|update|into)\s+(""?[\w$]+""?(?:\.""?[\w$]+""?)?)", RegexOptions.IgnoreCase)]
    private static partial Regex TableReferenceRegex();

    partial void OnEditContextChanged(EditableTableContext? value) => OnPropertyChanged(nameof(IsEditable));

    /// <summary>
    /// Establishes the edit context for a hand-typed query when its result maps
    /// cleanly onto one table: the wire metadata says every column reads a real
    /// attribute of the same table under its real name (no expressions, aliases,
    /// or joins mixing tables) and the full primary key is among the columns.
    /// One catalog lookup after the rows have already rendered; best-effort —
    /// any failure just leaves the grid read-only. A disqualified result gets a
    /// <see cref="ReadOnlyHint"/> instead, so the status bar can say *why*
    /// instead of the grid silently ignoring edit gestures.
    /// </summary>
    private async Task TryEnableEditingForQueryAsync(string executedSql, CancellationToken ct)
    {
        if (_schemaService is null)
        {
            return;
        }

        if (_connectionReadOnlyHint?.Invoke() is { } readOnly)
        {
            ReadOnlyHint = readOnly;
            return;
        }

        if (EditableResultDetector.CheckSingleTable(_columns, out var tableOid) is not EditBlocker.None and var columnsBlocker)
        {
            ReadOnlyHint = ReadOnlyHintFor(columnsBlocker, table: null);
            return;
        }

        // The metadata can't tell a self-join from a plain read: both sides
        // carry the one table's OID. The text can.
        if (EditableResultDetector.CheckRepeatedTable(executedSql) is not EditBlocker.None and var sourcesBlocker)
        {
            ReadOnlyHint = ReadOnlyHintFor(sourcesBlocker, table: null);
            return;
        }

        try
        {
            if (await _schemaService.GetEditableTableByOidAsync(tableOid, ct) is not { } table)
            {
                ReadOnlyHint = ReadOnlyHintFor(EditBlocker.NotAPlainTable, table: null);
                return;
            }

            var tableColumns = await _schemaService.GetColumnsAsync(table.Schema, table.Name, ct);
            if (EditableResultDetector.MatchPrimaryKey(_columns, tableColumns, out var primaryKey) is not EditBlocker.None and var matchBlocker)
            {
                ReadOnlyHint = matchBlocker == EditBlocker.UnreadableKey
                    ? UnreadableKeyHint(null, EditableResultDetector.FindUnreadableKey(
                        _columns, tableColumns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList()))
                    : ReadOnlyHintFor(matchBlocker, table);
                return;
            }

            EditContext = new EditableTableContext(table.Schema, table.Name, primaryKey, tableColumns);
        }
        catch
        {
            // Includes cancellation: the query itself already completed and its
            // rows are on screen, so a failed/cancelled catalog lookup must not
            // repaint the run as failed — editing simply stays off, hint-less
            // (the reason would be a guess).
        }
    }

    // One sentence per disqualifier, completing "Results are read-only: …" —
    // the status-bar tooltip is the only place these appear, so they say what
    // to change (include the key, drop the alias) where that's actionable.
    private static string ReadOnlyHintFor(EditBlocker blocker, RelationInfo? table) => blocker switch
    {
        EditBlocker.ComputedColumns => Strings.Results_HintComputedColumns,
        EditBlocker.MultipleTables => Strings.Results_HintMultipleTables,
        EditBlocker.RepeatedColumn => Strings.Results_HintRepeatedColumn,
        EditBlocker.NotAPlainTable => Strings.Results_HintNotPlainTable,
        EditBlocker.RenamedColumns => Strings.Results_HintRenamedColumns,
        EditBlocker.NoPrimaryKey => Strings.Results_HintNoPrimaryKey(TableName(table)),
        EditBlocker.PrimaryKeyNotSelected => Strings.Results_HintPrimaryKeyNotSelected(TableName(table)),
        EditBlocker.UnreadableKey => UnreadableKeyHint(table is null ? null : $"{table.Schema}.{table.Name}", key: null),
        EditBlocker.RepeatedTable => Strings.Results_HintRepeatedTable,
        _ => Strings.Results_HintNotMappable,
    };

    // The row-identity blocker needs the key column's name and type to be
    // useful, so it has its own phrasing helper both edit paths share.
    private static string UnreadableKeyHint(string? table, ColumnInfo? key) =>
        key is null
            ? Strings.Results_HintUnreadableKeyTable(table ?? Strings.Results_TheTable)
            : Strings.Results_HintUnreadableKeyColumn(key.Name, key.DataTypeName);

    private static string TableName(RelationInfo? table) => table is null ? Strings.Results_TheTable : $"{table.Schema}.{table.Name}";

    /// <summary>
    /// Commits an inline grid edit (the raw text typed into the cell editor)
    /// as a targeted UPDATE. The grid's own column bindings are one-way, so
    /// <paramref name="row"/> is never mutated by the UI itself - on success
    /// this applies the converted value and replaces the row (via
    /// ObservableCollection replace, since mutating an array element in
    /// place doesn't raise a UI change notification); on failure it simply
    /// does nothing, since the row was never touched.
    /// </summary>
    public async Task<bool> CommitCellEditAsync(object?[] row, int columnIndex, string newValueText)
    {
        HasError = false;

        if (EditContext is not { } context)
        {
            Status = Strings.Results_EditUnavailable;
            return false;
        }

        var columnName = ColumnNames[columnIndex];

        if (context.PrimaryKeyColumns.Contains(columnName))
        {
            Status = Strings.Results_EditPkUnsupported;
            return false;
        }

        var pkIndexes = context.PrimaryKeyColumns.Select(pk => ColumnNames.IndexOf(pk)).ToList();
        if (pkIndexes.Any(i => i < 0))
        {
            Status = Strings.Results_EditPkMissing;
            return false;
        }

        if (!TryConvertEdit(context, columnIndex, newValueText, out var newValue, out var castType, out var conversionError))
        {
            Status = conversionError!;
            HasError = true;
            return false;
        }

        if (ShouldStageChanges)
        {
            // False when staging was refused (row staged for delete, a key that
            // can't identify the row), so the grid doesn't treat it as saved.
            return StageCellValue(context, row, pkIndexes, columnIndex, columnName, newValue, castType);
        }

        var whereClause = string.Join(
            " AND ",
            context.PrimaryKeyColumns.Select((pk, n) => $"{SqlIdentifier.Quote(pk)} = @pk{n}"));

        var valueExpression = castType is null ? "@value" : $"CAST(@value AS {castType})";
        var sql = $"""
            UPDATE {SqlIdentifier.Quote(context.Schema)}.{SqlIdentifier.Quote(context.Table)}
            SET {SqlIdentifier.Quote(columnName)} = {valueExpression}
            WHERE {whereClause}
            """;

        var parameters = new Dictionary<string, object?> { ["value"] = newValue };
        for (var n = 0; n < pkIndexes.Count; n++)
        {
            parameters[$"pk{n}"] = row[pkIndexes[n]];
        }

        try
        {
            await _engine.ExecuteNonQueryAsync(sql, parameters, CancellationToken.None);
            ReplaceRowCell(row, columnIndex, newValue);
            Status = Strings.Results_CellSaved($"{context.Schema}.{context.Table}.{columnName}");
            return true;
        }
        catch (Exception ex)
        {
            Status = Strings.Results_UpdateFailed(ex.Message);
            HasError = true;
            return false;
        }
    }

    // Turns typed text into the value an UPDATE sends for one column. Values a
    // CLR conversion can't express — enum labels, array/composite/json
    // literals, and the CastText family (network, geometric, range,
    // bit-string, xml, tsvector/tsquery, jsonpath, bytea, …, all of which
    // Postgres won't implicitly assign from text) — travel as raw text and get
    // parsed server-side via a cast to the declared type (castType), the same
    // mechanism the Add-row dialog uses for every value. A cheap client-side
    // structure check catches malformed hand-typed array/composite/json
    // literals before anything is sent; the CastText types have no cheap check
    // and defer to Postgres (the cast's error).
    private bool TryConvertEdit(EditableTableContext context, int columnIndex, string text, out object? value, out string? castType, out string? error)
    {
        var columnName = ColumnNames[columnIndex];
        var columnMeta = context.Column(columnName);
        castType = CastTypeFor(columnMeta);
        value = null;
        error = null;

        if (castType is not null)
        {
            var syntaxError = columnMeta!.Editor switch
            {
                ColumnValueEditor.Array => PgValueSyntax.ValidateArray(text),
                ColumnValueEditor.Composite => PgValueSyntax.ValidateComposite(text),
                ColumnValueEditor.Json => PgValueSyntax.ValidateJson(text),
                _ => null,
            };

            if (syntaxError is not null)
            {
                error = Strings.Results_InvalidValue(columnName, syntaxError);
                return false;
            }

            value = text;
            return true;
        }

        try
        {
            value = ConvertEditedValue(text, columnIndex);
            return true;
        }
        catch (Exception ex)
        {
            error = Strings.Results_InvalidValue(columnName, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Stages several cells of one row at once — the row-detail sidebar's
    /// Stage. Always staged, whatever safe mode says: a form of edits is one
    /// change to review, so it goes into the same <see cref="PendingChanges"/>
    /// set, and so through the same review dialog and conflict-checked commit,
    /// as every other staged edit. A null text means SQL NULL. All-or-nothing
    /// up front: every value is converted before any is staged, so one bad
    /// field leaves the set untouched. Returns the row as the grid now holds
    /// it (staging replaces the row instance) and null on success, or an error.
    /// </summary>
    public (object?[] Row, string? Error) StageRowEdits(object?[] row, IReadOnlyList<(int ColumnIndex, string? Text)> edits)
    {
        HasError = false;
        if (EditContext is not { } context)
        {
            return (row, Strings.Results_EditUnavailable);
        }

        var pkIndexes = context.PrimaryKeyColumns.Select(pk => ColumnNames.IndexOf(pk)).ToList();
        if (pkIndexes.Any(i => i < 0))
        {
            return (row, Strings.Results_EditPkMissing);
        }

        var converted = new List<(int Index, string Column, object? Value, string? Cast)>(edits.Count);
        foreach (var (index, text) in edits)
        {
            var column = ColumnNames[index];
            if (context.PrimaryKeyColumns.Contains(column))
            {
                return (row, Strings.Results_EditPartOfKey(column));
            }

            if (text is null)
            {
                converted.Add((index, column, null, null));
            }
            else if (TryConvertEdit(context, index, text, out var value, out var cast, out var error))
            {
                converted.Add((index, column, value, cast));
            }
            else
            {
                return (row, error);
            }
        }

        var current = row;
        foreach (var (index, column, value, cast) in converted)
        {
            if (StageCellValueCore(context, current, pkIndexes, index, column, value, cast) is not { } updated)
            {
                return (current, Status);
            }

            current = updated;
        }

        Status = converted.Count == 1
            ? Strings.Results_StagedCell($"{context.Schema}.{context.Table}.{converted[0].Column}")
            : Strings.Results_StagedFields(converted.Count, $"{context.Schema}.{context.Table}");
        return (current, null);
    }

    /// <summary>
    /// Sets a single cell to SQL NULL via a targeted primary-key-keyed
    /// UPDATE. Inline editing can't express NULL (an emptied editor is an
    /// empty string), so this is the explicit gesture behind the grid's
    /// "Set cell to NULL" context-menu action. On success the row is
    /// replaced in place (same replace-not-mutate rule as
    /// <see cref="CommitCellEditAsync"/>).
    /// </summary>
    public async Task SetCellNullAsync(object?[] row, int columnIndex)
    {
        HasError = false;

        if (EditContext is not { } context)
        {
            Status = Strings.Results_EditUnavailable;
            return;
        }

        if (columnIndex < 0 || columnIndex >= ColumnNames.Count)
        {
            return;
        }

        var columnName = ColumnNames[columnIndex];

        if (context.PrimaryKeyColumns.Contains(columnName))
        {
            Status = Strings.Results_PkNotNull;
            HasError = true;
            return;
        }

        var pkIndexes = context.PrimaryKeyColumns.Select(pk => ColumnNames.IndexOf(pk)).ToList();
        if (pkIndexes.Any(i => i < 0))
        {
            Status = Strings.Results_EditPkMissing;
            return;
        }

        if (ShouldStageChanges)
        {
            StageCellValue(context, row, pkIndexes, columnIndex, columnName, null);
            return;
        }

        var whereClause = string.Join(
            " AND ",
            context.PrimaryKeyColumns.Select((pk, n) => $"{SqlIdentifier.Quote(pk)} = @pk{n}"));

        var sql = $"""
            UPDATE {SqlIdentifier.Quote(context.Schema)}.{SqlIdentifier.Quote(context.Table)}
            SET {SqlIdentifier.Quote(columnName)} = NULL
            WHERE {whereClause}
            """;

        var parameters = new Dictionary<string, object?>();
        for (var n = 0; n < pkIndexes.Count; n++)
        {
            parameters[$"pk{n}"] = row[pkIndexes[n]];
        }

        try
        {
            await _engine.ExecuteNonQueryAsync(sql, parameters, CancellationToken.None);
            ReplaceRowCell(row, columnIndex, null);
            Status = Strings.Results_CellSetNull($"{context.Schema}.{context.Table}.{columnName}");
        }
        catch (Exception ex)
        {
            Status = Strings.Results_UpdateFailed(ex.Message);
            HasError = true;
        }
    }

    /// <summary>
    /// Converts the cell editor's raw text back to the column's real CLR
    /// type, so the parameter Npgsql sends matches what the column expects
    /// (a bare string parameter against, say, a numeric column fails with a
    /// Postgres type-mismatch error, since text isn't assignment-castable to
    /// most non-text types).
    /// </summary>
    private object ConvertEditedValue(string text, int columnIndex) =>
        columnIndex < _columns.Count
            ? ParseEditedText(text, _columns[columnIndex].ClrType, _columns[columnIndex].DataTypeName)
            : text;

    /// <summary>
    /// The conversion behind <see cref="ConvertEditedValue"/>, on its own so the
    /// round trip with the grid's text (<c>CellText.Preview</c>, which pre-fills
    /// the inline editor) can be tested without a result set: whatever the grid
    /// shows for a value must read back as that same value.
    /// </summary>
    /// <param name="text">What the editor holds.</param>
    /// <param name="targetType">The CLR type Npgsql reads the column as.</param>
    /// <param name="dataTypeName">The column's wire type ("timestamp with time zone", …).</param>
    public static object ParseEditedText(string text, Type targetType, string? dataTypeName)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlying == typeof(string))
        {
            return text;
        }

        if (underlying == typeof(Guid))
        {
            return Guid.Parse(text);
        }

        // Common Postgres types Npgsql maps to CLR types that don't implement
        // IConvertible (timestamptz→DateTimeOffset, date→DateOnly, time→TimeOnly,
        // interval→TimeSpan). Convert.ChangeType throws on these, so a raw string
        // would fall through and hit a Postgres type-mismatch - parse explicitly.
        if (underlying == typeof(DateTimeOffset))
        {
            return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        }

        if (underlying == typeof(DateOnly))
        {
            return IsInfinity(text, out var positive)
                ? positive ? DateOnly.MaxValue : DateOnly.MinValue
                : DateOnly.Parse(text, CultureInfo.InvariantCulture);
        }

        if (underlying == typeof(TimeOnly))
        {
            return TimeOnly.Parse(text, CultureInfo.InvariantCulture);
        }

        if (underlying == typeof(TimeSpan))
        {
            // Postgres allows time '24:00:00', which the grid shows as such;
            // TimeSpan.Parse reads a 24 in the hours place as out of range.
            return text.Trim() == "24:00:00"
                ? TimeSpan.FromHours(24)
                : TimeSpan.Parse(text, CultureInfo.InvariantCulture);
        }

        // Npgsql is strict about DateTime.Kind: timestamptz only accepts Utc,
        // timestamp (without time zone) only accepts non-Utc. The two column
        // flavors also interpret the text differently, so handle them apart.
        if (underlying == typeof(DateTime))
        {
            // The grid shows Npgsql's infinities as Postgres spells them
            // (CellText.Temporal); these are the values Npgsql writes back as
            // 'infinity' and '-infinity'.
            var isTimestampTz = dataTypeName?.Contains("with time zone", StringComparison.OrdinalIgnoreCase) == true;
            if (IsInfinity(text, out var positive))
            {
                var edge = positive ? DateTime.MaxValue : DateTime.MinValue;
                return DateTime.SpecifyKind(edge, isTimestampTz ? DateTimeKind.Utc : DateTimeKind.Unspecified);
            }

            if (isTimestampTz)
            {
                // timestamptz: an offset-less value is taken as UTC (what the
                // grid displays), an offset-bearing one as its real instant.
                return DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            }

            // timestamp without time zone: Postgres stores the wall-clock time
            // as written and ignores any offset. DateTimeOffset.DateTime yields
            // exactly that typed wall clock — timezone-independent — which we
            // then mark Unspecified for Npgsql.
            return DateTime.SpecifyKind(DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).DateTime, DateTimeKind.Unspecified);
        }

        if (typeof(IConvertible).IsAssignableFrom(underlying))
        {
            return Convert.ChangeType(text, underlying, CultureInfo.InvariantCulture);
        }

        return text;
    }

    private static bool IsInfinity(string text, out bool positive)
    {
        var word = text.Trim();
        positive = !word.StartsWith('-');
        return word.Equals("infinity", StringComparison.OrdinalIgnoreCase)
               || word.Equals("+infinity", StringComparison.OrdinalIgnoreCase)
               || word.Equals("-infinity", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deletes the given rows from the mapped table as one atomic batch — a
    /// primary-key-keyed DELETE per row, each checked for exactly one row
    /// affected, run through <see cref="QueryEngine.ApplyBatchAsync(IReadOnlyList{ParameterizedStatement}, CancellationToken)"/>'s
    /// own transaction. Before this, each row ran its own autocommit DELETE, so
    /// a failure partway through (a blocking trigger, a lost connection) left
    /// whatever had already committed deleted and the rest untouched (security
    /// audit 2026-09, finding 6) — the status message even said so ("Delete
    /// failed after N row(s)"). Now it is all-or-nothing: either every row goes
    /// or none does. In browse mode the page is reloaded afterward either way
    /// (so paging/counts stay correct and reflect the server, whether the
    /// delete landed or not); otherwise the rows are dropped from the grid in
    /// place, only on success. Returns how many rows were deleted.
    /// </summary>
    public async Task<int> DeleteRowsAsync(IReadOnlyList<object?[]> rows)
    {
        HasError = false;

        if (EditContext is not { PrimaryKeyColumns.Count: > 0 } context)
        {
            Status = Strings.Results_DeleteUnavailable;
            HasError = true;
            return 0;
        }

        var pkIndexes = context.PrimaryKeyColumns.Select(pk => ColumnNames.IndexOf(pk)).ToList();
        if (pkIndexes.Any(i => i < 0))
        {
            Status = Strings.Results_DeletePkMissing;
            HasError = true;
            return 0;
        }

        if (ShouldStageChanges)
        {
            StageDeletes(context, pkIndexes, rows);
            return 0;
        }

        var whereClause = string.Join(
            " AND ",
            context.PrimaryKeyColumns.Select((pk, n) => $"{SqlIdentifier.Quote(pk)} = @pk{n}"));

        var sql = $"DELETE FROM {SqlIdentifier.Quote(context.Schema)}.{SqlIdentifier.Quote(context.Table)} WHERE {whereClause}";

        var statements = rows.Select(row =>
        {
            var parameters = new Dictionary<string, object?>();
            for (var n = 0; n < pkIndexes.Count; n++)
            {
                parameters[$"pk{n}"] = row[pkIndexes[n]];
            }

            return new ParameterizedStatement(sql, parameters, ExpectedRowsAffected: 1);
        }).ToList();

        var deleted = 0;
        try
        {
            deleted = await _engine.ApplyBatchAsync(statements, CancellationToken.None);

            if (Browse is null)
            {
                RemoveRowsFromGrid(rows);
            }

            Status = Strings.Results_Deleted(deleted, deleted.ToString("N0"));
        }
        catch (Exception ex)
        {
            deleted = 0;
            Status = Strings.Results_DeleteFailed(ex.Message);
            HasError = true;
        }

        if (Browse is { } browse)
        {
            await browse.LoadAsync();
        }
        else
        {
            RowCountText = RowLabel(Rows.Count);
        }

        return deleted;
    }

    // Past this many rows a delete swaps in a new row list instead of removing
    // each row from the one the grid shows.
    private const int RowByRowRemovalLimit = 50;

    /// <summary>
    /// Takes deleted rows off the grid. A few go one by one, which keeps the
    /// grid's scroll position and selection where they were. Many go in one swap
    /// of <see cref="Rows"/>, as a run delivers its rows: each removal from the
    /// list the grid shows costs the DataGrid a notification (about 200 µs a row)
    /// and shifts the list, so a select-all delete of a 100,000-row result went
    /// through a hundred thousand of them.
    /// </summary>
    private void RemoveRowsFromGrid(IReadOnlyList<object?[]> rows)
    {
        if (rows.Count <= RowByRowRemovalLimit)
        {
            foreach (var row in rows)
            {
                Rows.Remove(row);
            }

            return;
        }

        // Rows are arrays, so this is reference identity: the grid's own rows.
        var removed = new HashSet<object?[]>(rows);
        Rows = new AvaloniaList<object?[]>(Rows.Where(row => !removed.Contains(row)));
    }

    /// <summary>Reloads whatever the grid currently shows — the browse page if browsing, else the last query — after an out-of-band change (e.g. a row insert).</summary>
    public Task RefreshCurrentAsync() =>
        // Full buffer, never the current selection: a background reload after an
        // out-of-band change re-runs what's on screen, independent of any live
        // highlight (unlike the user-driven RunCommand).
        Browse is { } browse ? browse.LoadAsync() : RunCoreAsync(Sql, trackAsFullRun: true, documentOffset: 0);

    // --- Safe mode: staged changes ------------------------------------------

    /// <summary>A grid row's relationship to the staged change set, for dirty-row highlighting.</summary>
    public enum RowStagingState
    {
        None,
        Edited,
        Deleted,
    }

    // Stages one cell's converted value and shows it in the grid without
    // touching the database. Shared by inline edits and "Set cell to NULL".
    private bool StageCellValue(EditableTableContext context, object?[] row, IReadOnlyList<int> pkIndexes, int columnIndex, string columnName, object? newValue, string? castType = null) =>
        StageCellValueCore(context, row, pkIndexes, columnIndex, columnName, newValue, castType) is not null;

    // As StageCellValue, returning the row instance the grid now holds (the
    // staged value replaces the row wholesale), or null when staging was
    // refused — a caller staging several cells of one row needs the new
    // instance to stage the next one against.
    private object?[]? StageCellValueCore(EditableTableContext context, object?[] row, IReadOnlyList<int> pkIndexes, int columnIndex, string columnName, object? newValue, string? castType)
    {
        if (EnsurePendingSet(context, out var error) is not { } pending)
        {
            Status = error!;
            HasError = true;
            return null;
        }

        var pkValues = PkValuesOf(row, pkIndexes);
        if (UnsupportedIdentity(context, pkValues) is { } identityError)
        {
            Status = identityError;
            HasError = true;
            return null;
        }

        try
        {
            // The snapshot is taken before the grid shows the staged value, so
            // it is the row as the user saw it; the set keeps only the first.
            pending.StageEdit(pkValues, columnName, newValue, castType, SnapshotOf(context, row));
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
            HasError = true;
            return null;
        }

        var updated = ReplaceRowCell(row, columnIndex, newValue);
        NotifyPendingChangesChanged();
        Status = Strings.Results_StagedCell($"{context.Schema}.{context.Table}.{columnName}");
        return updated;
    }

    // Stages deletes for the given rows; a row already staged for deletion is
    // unstaged instead, so Delete toggles the mark.
    private void StageDeletes(EditableTableContext context, IReadOnlyList<int> pkIndexes, IReadOnlyList<object?[]> rows)
    {
        if (EnsurePendingSet(context, out var error) is not { } pending)
        {
            Status = error!;
            HasError = true;
            return;
        }

        // All or nothing: a multi-row selection with one unidentifiable row
        // stages none of them, rather than some.
        foreach (var row in rows)
        {
            if (UnsupportedIdentity(context, PkValuesOf(row, pkIndexes)) is { } identityError)
            {
                Status = identityError;
                HasError = true;
                return;
            }
        }

        var staged = 0;
        var unstaged = 0;
        foreach (var row in rows)
        {
            var pkValues = PkValuesOf(row, pkIndexes);
            if (pending.IsRowDeleted(pkValues))
            {
                pending.UnstageDelete(pkValues);
                unstaged++;
            }
            else
            {
                pending.StageDelete(pkValues, SnapshotOf(context, row));
                staged++;
            }
        }

        NotifyPendingChangesChanged();
        Status = (staged, unstaged) switch
        {
            (> 0, 0) => Strings.Results_StagedDeletes(staged),
            (0, > 0) => Strings.Results_UnstagedDeletes(unstaged),
            _ => Strings.Results_StagedUnstagedDeletes(staged, unstaged),
        };
    }

    /// <summary>
    /// Stages an INSERT (safe mode's Add-row path). Returns an error message to
    /// show in the dialog, or null on success.
    /// </summary>
    public string? TryStageInsert(IReadOnlyList<PendingInsertValue> values)
    {
        if (EditContext is not { } context)
        {
            return Strings.Results_StagingUnavailable;
        }

        if (EnsurePendingSet(context, out var error) is not { } pending)
        {
            return error;
        }

        pending.StageInsert(values);
        NotifyPendingChangesChanged();
        Status = Strings.Results_StagedInsert;
        HasError = false;
        return null;
    }

    private bool CanCommitPending() => HasPendingChanges && !IsRunning;

    /// <summary>
    /// The conflict the last commit was rolled back for, or null. Set by
    /// <see cref="CommitPendingAsync"/> so the window can show the
    /// before / current / proposed comparison right after the commit returns;
    /// cleared by the next commit, a restage, or anything that empties the set.
    /// </summary>
    [ObservableProperty]
    private StagedChangesConflictException? _lastCommitConflict;

    /// <summary>
    /// Applies every staged change as one transaction, then reloads the grid
    /// from the server. Every staged edit and delete is first checked against
    /// the server's current row (<see cref="PendingChangeSet.BuildRowCheck"/>):
    /// if another session changed or deleted one since it was loaded, the
    /// whole batch rolls back and <see cref="LastCommitConflict"/> says which
    /// rows and how. Any failure applies nothing and keeps the set staged, so
    /// the user can fix the offending change, restage, or discard.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCommitPending))]
    private async Task CommitPendingAsync()
    {
        if (PendingChanges is not { IsEmpty: false } pending)
        {
            return;
        }

        HasError = false;
        LastCommitConflict = null;
        var count = pending.Count;

        try
        {
            var affected = await _engine.ApplyBatchAsync(pending.BuildStatements(), pending.BuildRowCheck(), CancellationToken.None);
            ClearPendingSet();
            await RefreshCurrentAsync();
            Status = Strings.Results_Committed(count, RowLabel(affected));
            HasError = false;
        }
        catch (StagedChangesConflictException conflict)
        {
            LastCommitConflict = conflict;
            Status = conflict.Message;
            HasError = true;
        }
        catch (Exception ex)
        {
            Status = Strings.Results_CommitFailed(ex.Message);
            HasError = true;
        }
    }

    /// <summary>
    /// "Reload and restage" after a conflict: keeps the staged values, re-bases
    /// the changed rows onto what the server holds now, drops staged changes to
    /// rows that no longer exist, and reloads the grid so the user sees the
    /// current rows under their staged values before committing again. Nothing
    /// is committed here.
    /// </summary>
    public async Task RestageAfterConflictAsync()
    {
        if (LastCommitConflict is not { } conflict || PendingChanges is not { } pending)
        {
            return;
        }

        var (rebased, dropped) = pending.Rebase(conflict.Conflicts);
        LastCommitConflict = null;
        NotifyPendingChangesChanged();
        await RefreshCurrentAsync();

        var parts = new List<string>(2);
        if (rebased > 0)
        {
            parts.Add(Strings.Results_Restaged(rebased));
        }

        if (dropped > 0)
        {
            parts.Add(Strings.Results_StagedDropped(dropped));
        }

        Status = parts.Count == 0
            ? Strings.Results_ReloadedNothing
            : Strings.Results_Reloaded(string.Join(", ", parts));
        HasError = false;
    }

    /// <summary>Unstages just the conflicting rows, keeps the rest of the set, and reloads the grid.</summary>
    public async Task UnstageConflictsAsync()
    {
        if (LastCommitConflict is not { } conflict || PendingChanges is not { } pending)
        {
            return;
        }

        var count = pending.Unstage(conflict.Conflicts);
        LastCommitConflict = null;
        if (pending.IsEmpty)
        {
            ClearPendingSet();
        }
        else
        {
            NotifyPendingChangesChanged();
        }

        await RefreshCurrentAsync();
        Status = Strings.Results_UnstagedConflicts(count, Strings.Results_StagedLeft(pending.Count));
        HasError = false;
    }

    /// <summary>Drops every staged change and reloads the grid so it shows server values again.</summary>
    [RelayCommand(CanExecute = nameof(CanCommitPending))]
    private async Task DiscardPendingAsync()
    {
        if (PendingChanges is not { IsEmpty: false } pending)
        {
            return;
        }

        var count = pending.Count;
        ClearPendingSet();
        await RefreshCurrentAsync();
        Status = Strings.Results_Discarded(count);
        HasError = false;
    }

    /// <summary>How the given grid row relates to the staged set — drives the view's dirty-row highlighting.</summary>
    public RowStagingState GetRowStaging(object?[] row)
    {
        if (PendingChanges is not { IsEmpty: false } pending
            || PendingPkIndexes(pending) is not { } pkIndexes)
        {
            return RowStagingState.None;
        }

        var pkValues = PkValuesOf(row, pkIndexes);
        if (pending.IsRowDeleted(pkValues))
        {
            return RowStagingState.Deleted;
        }

        return pending.IsRowEdited(pkValues) ? RowStagingState.Edited : RowStagingState.None;
    }

    // Returns a per-table change set matching the edit context, creating it on
    // first use. Staging against a different table than an existing set is
    // refused — one set, one table, one commit.
    private PendingChangeSet? EnsurePendingSet(EditableTableContext context, out string? error)
    {
        if (PendingChanges is { } existing)
        {
            if (!string.Equals(existing.Schema, context.Schema, StringComparison.Ordinal)
                || !string.Equals(existing.Table, context.Table, StringComparison.Ordinal))
            {
                error = Strings.Results_CommitFirst($"{existing.Schema}.{existing.Table}");
                return null;
            }

            error = null;
            return existing;
        }

        error = null;
        return PendingChanges = new PendingChangeSet(
            context.Schema,
            context.Table,
            context.PrimaryKeyColumns,
            context.PrimaryKeyColumns.Select(pk => CastTypeFor(context.Column(pk))).ToList());
    }

    // The declared type a value must be cast to server-side — the same rule
    // CommitCellEditAsync applies to edited values, reused for key parts so a
    // composite key with an enum or composite part still targets its row.
    private static string? CastTypeFor(ColumnDetail? column) =>
        column?.Editor is ColumnValueEditor.Enum or ColumnValueEditor.Array or ColumnValueEditor.Composite
            or ColumnValueEditor.Json or ColumnValueEditor.CastText
            // Qualified outside pg_catalog, so a schema created after the tab
            // read the columns can't shadow the type (audit 2026-09, finding 18).
            ? column.CastTargetType
            : null;

    // The row as the user sees it right now, limited to real columns of the
    // edited table: what safe mode's commit compares the server's row against.
    private RowSnapshot SnapshotOf(EditableTableContext context, object?[] row)
    {
        var columns = new List<string>(ColumnNames.Count);
        var values = new List<object?>(ColumnNames.Count);
        for (var i = 0; i < ColumnNames.Count && i < row.Length; i++)
        {
            if (context.Column(ColumnNames[i]) is not null)
            {
                columns.Add(ColumnNames[i]);
                values.Add(row[i]);
            }
        }

        return new RowSnapshot(columns, values);
    }

    // A row whose key the client only has as a placeholder can't be targeted by
    // an UPDATE/DELETE or checked for concurrent changes. The edit context
    // already refuses a key *column* of such a type; this catches the cell
    // that slipped through anyway (a per-cell read failure).
    private static string? UnsupportedIdentity(EditableTableContext context, object?[] pkValues)
    {
        for (var i = 0; i < pkValues.Length; i++)
        {
            if (QueryEngine.IsUnreadableCell(pkValues[i]))
            {
                return Strings.Results_CantStageRow(context.PrimaryKeyColumns[i]);
            }
        }

        return null;
    }

    private void ClearPendingSet()
    {
        PendingChanges = null;
        LastCommitConflict = null;
        NotifyPendingChangesChanged();
    }

    // Refreshes everything derived from the staged set: the status-bar summary
    // text (whose change notification is also the view's cue to repaint row
    // highlights) and the commit/discard availability.
    private void NotifyPendingChangesChanged()
    {
        // Deliberately terse — this shares one status-bar line with the
        // metrics and paging segments; the review dialog carries the long form.
        PendingChangesText = PendingChanges is { IsEmpty: false } pending
            ? Strings.Results_PendingSummary(pending.Count, $"{pending.Schema}.{pending.Table}")
            : null;
        // A mutation can leave the summary text equal (e.g. staging one delete
        // while unstaging another), which the property setter would swallow —
        // re-raise unconditionally so the view always repaints row washes.
        OnPropertyChanged(nameof(PendingChangesText));
        OnPropertyChanged(nameof(HasPendingChanges));
        CommitPendingCommand.NotifyCanExecuteChanged();
        DiscardPendingCommand.NotifyCanExecuteChanged();
    }

    // The staged set's primary-key columns as indexes into the current result's
    // columns, or null when the result doesn't carry them all (different query
    // on screen: no highlighting, no re-apply).
    private List<int>? PendingPkIndexes(PendingChangeSet pending)
    {
        var indexes = new List<int>(pending.PrimaryKeyColumns.Count);
        foreach (var pk in pending.PrimaryKeyColumns)
        {
            var index = ColumnNames.IndexOf(pk);
            if (index < 0)
            {
                return null;
            }

            indexes.Add(index);
        }

        return indexes;
    }

    private static object?[] PkValuesOf(object?[] row, IReadOnlyList<int> pkIndexes)
    {
        var values = new object?[pkIndexes.Count];
        for (var i = 0; i < pkIndexes.Count; i++)
        {
            values[i] = pkIndexes[i] < row.Length ? row[pkIndexes[i]] : null;
        }

        return values;
    }

    // After the grid reloads from the server (re-run, browse page load), the
    // fresh rows show server values — put the staged values back on matching
    // rows so what's on screen stays what a commit would produce.
    private void ReapplyPendingEditsToGrid()
    {
        if (PendingChanges is not { IsEmpty: false } pending
            || PendingPkIndexes(pending) is not { } pkIndexes)
        {
            return;
        }

        for (var r = 0; r < Rows.Count; r++)
        {
            var row = Rows[r];
            if (pending.GetRowEdits(PkValuesOf(row, pkIndexes)) is not { } edits)
            {
                continue;
            }

            var updated = (object?[])row.Clone();
            var changed = false;
            foreach (var (column, value) in edits)
            {
                var index = ColumnNames.IndexOf(column);
                if (index >= 0 && index < updated.Length && !Equals(updated[index], value))
                {
                    updated[index] = value;
                    changed = true;
                }
            }

            if (changed)
            {
                Rows[r] = updated;
            }
        }
    }

    // Replaces the row wholesale (mutating an array element in place doesn't
    // raise a UI change notification) with one cell's new value.
    // Returns the replacement (or the row itself when it's no longer on screen).
    private object?[] ReplaceRowCell(object?[] row, int columnIndex, object? value)
    {
        var rowIndex = Rows.IndexOf(row);
        if (rowIndex < 0)
        {
            return row;
        }

        var updated = (object?[])row.Clone();
        updated[columnIndex] = value;
        Rows[rowIndex] = updated;
        return updated;
    }

    /// <summary>Where an export's rows come from; see <see cref="ChooseExportSource"/>.</summary>
    /// <param name="Sql">The browse query to run again for every row, or null to write the rows the grid holds.</param>
    /// <param name="Shortfall">Why the grid's rows are all an export can write although there are more; null when nothing is missing.</param>
    public sealed record ExportSource(string? Sql, string? Shortfall);

    /// <summary>
    /// Decides what an export writes. When the grid holds the whole result it is
    /// written as is; no second round trip. When it doesn't, only a browse page
    /// query is run again with no limit and streamed to the file: it is ours, a
    /// plain <c>SELECT</c> of one table, and safe to run twice by construction. A
    /// hand-written query is never run again, whatever it looks like (2026-09
    /// security audit, finding 1): a <c>SELECT</c> of a function that writes reads
    /// as harmless and is not, and no lexical check can tell the two apart. Where
    /// the rest can't be read, the export still writes what's shown and
    /// <see cref="ExportSource.Shortfall"/> says so, rather than letting a partial
    /// file pass for a complete one.
    /// </summary>
    public ExportSource ChooseExportSource()
    {
        if (SelectedSection is { } section)
        {
            return new ExportSource(null, section.CapText is null
                ? null
                : Strings.Results_ExportShortfallScript);
        }

        string? sql;
        bool complete;
        if (ShownBrowse is { } browse)
        {
            sql = browse.BuildExportSql();
            complete = browse.Offset == 0 && !browse.CanGoNext;
        }
        else
        {
            sql = null;
            complete = CapText is null;
        }

        if (complete)
        {
            return new ExportSource(null, null);
        }

        // Inside a transaction the engine reads everything into memory (see
        // QueryEngine.ExecuteAsync), which is exactly what an export past the cap
        // can't afford, and running on another connection would miss the
        // transaction's own uncommitted rows.
        if (_engine.IsInTransaction)
        {
            return new ExportSource(null, Strings.Results_ExportShortfallTransaction);
        }

        if (sql is null)
        {
            return new ExportSource(null, Strings.Results_ExportShortfallQuery);
        }

        return new ExportSource(sql, null);
    }

    /// <summary>
    /// Writes this tab's result to <paramref name="destination"/> as CSV or JSON:
    /// every row, not just the grid's (<see cref="ChooseExportSource"/>). Runs like
    /// a query does, so the status bar shows progress and Cancel stops it. The
    /// grid is left untouched.
    /// </summary>
    /// <returns>
    /// True when the file is complete; false when the export was cancelled or
    /// failed, and the caller should delete the partial file.
    /// </returns>
    /// <param name="spreadsheetSafe">CSV only: neutralize text cells a spreadsheet would run as a formula (<see cref="ResultExporter.NeutralizeFormula"/>).</param>
    public async Task<bool> ExportAsync(ExportFormat format, Stream destination, string fileName, bool spreadsheetSafe = false)
    {
        if (IsRunning)
        {
            return false;
        }

        var source = ChooseExportSource();
        var gridColumns = ColumnNames.ToList();
        var gridTypes = ColumnTypes();
        var gridRows = Rows.ToList();

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        HasError = false;
        Status = Strings.Results_Exporting;

        // Progress ticks are posted from the writer's thread, so one can still be
        // queued when the export ends; it must not overwrite the final line.
        var finished = false;

        try
        {
            IReadOnlyList<string> columns = gridColumns;
            IReadOnlyList<string?> types = gridTypes;
            IAsyncEnumerable<RowBatch> batches = InBatches(gridRows);

            if (source.Sql is { } sql)
            {
                // A profile's statement timeout is for a statement that runs
                // away; an export runs long on purpose and has Cancel.
                switch (await _engine.ExecuteAsync(sql, ct, maxRows: null, withoutStatementTimeout: true))
                {
                    case ResultSet set:
                        columns = [.. set.Columns.Select(c => c.Name)];
                        types = [.. set.Columns.Select(c => c.DataTypeName)];
                        batches = set.Batches;
                        break;
                    case MaterializedResultSet materialized:
                        columns = [.. materialized.Columns.Select(c => c.Name)];
                        types = [.. materialized.Columns.Select(c => c.DataTypeName)];
                        batches = InBatches(materialized.Rows);
                        break;
                    case QueryError error:
                        Status = Strings.Results_ExportFailed(error.Message);
                        HasError = true;
                        return false;
                    default:
                        Status = Strings.Results_ExportNoRows;
                        HasError = true;
                        return false;
                }
            }

            // Off the UI thread, for the reason RunCoreAsync gives. No token on
            // Task.Run itself: a task cancelled before it starts would never
            // enumerate the batches, and only enumerating them closes the
            // connection the engine handed over with them.
            var lastStatus = Stopwatch.StartNew();
            var written = await Task.Run(() => ResultExporter.WriteStreamingAsync(format, destination, columns, batches, rows =>
            {
                if (lastStatus.ElapsedMilliseconds >= 100)
                {
                    lastStatus.Restart();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!finished)
                        {
                            Status = Strings.Results_ExportingProgress(RowLabel(rows));
                        }
                    });
                }
            }, ct, spreadsheetSafe, types));

            Status = source.Shortfall is { } shortfall
                ? Strings.Results_ExportedPartial(RowLabel(written), fileName, shortfall)
                : Strings.Results_Exported(RowLabel(written), fileName);
            return true;
        }
        catch (OperationCanceledException)
        {
            Status = Strings.Results_ExportCancelled;
            return false;
        }
        catch (Exception ex)
        {
            // A dropped connection mid-stream, or the file itself failing (disk
            // full, the file locked by the spreadsheet that has it open).
            Status = Strings.Results_ExportFailed(ex.Message);
            HasError = true;
            return false;
        }
        finally
        {
            finished = true;
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    // The grid's rows, cut into batches so a big one reports progress and
    // cancels like a streamed result does.
    private static IAsyncEnumerable<RowBatch> InBatches(IReadOnlyList<object?[]> rows) =>
        rows.Chunk(1000).Select(chunk => new RowBatch(chunk)).ToAsyncEnumerable();

    /// <summary>The clipboard "Copy as" shapes the results grid offers.</summary>
    public enum CopyFormat
    {
        Tsv,
        Csv,
        Json,
        Markdown,
        Insert,
    }

    /// <summary>
    /// The most text a copy puts on the clipboard: 64 Mi characters, 128 MB as
    /// UTF-16. A grid holds up to <see cref="MaxDisplayBytes"/> of values, and
    /// formatted as text that is more than a clipboard (or the spreadsheet it is
    /// pasted into) takes gracefully; Export writes any size to a file.
    /// </summary>
    public const int MaxCopyChars = 64 * 1024 * 1024;

    // A copy of this many rows says on the status line that it is under way and
    // when it lands; smaller ones finish before anyone could read it.
    private const int CopyProgressRows = 10_000;

    /// <summary>
    /// Renders the given rows (or the whole result set when <paramref name="selectedRows"/> is empty) in
    /// <paramref name="format"/> for the clipboard. Returns null when there's nothing to copy, or when the
    /// text would pass <see cref="MaxCopyChars"/>, which the status line then says. INSERT statements
    /// target the edited table when the result set maps to one, otherwise a <c>table_name</c> placeholder.
    /// <paramref name="spreadsheetSafe"/> applies to the TSV and CSV shapes, the two a spreadsheet takes a
    /// paste of (<see cref="ResultExporter.NeutralizeFormula"/>).
    /// </summary>
    /// <remarks>
    /// The rows and column names are read here, on the UI thread; the text is built on the thread pool.
    /// Ctrl+A, Ctrl+C over a full grid formats up to 100,000 rows, which on the UI thread froze the window
    /// for seconds before anything reached the clipboard.
    /// </remarks>
    public async Task<string?> CopyRowsAsync(CopyFormat format, IReadOnlyList<object?[]> selectedRows, bool spreadsheetSafe = false)
    {
        IReadOnlyList<object?[]> rows = selectedRows.Count > 0 ? selectedRows : [.. Rows];
        if (rows.Count == 0 || ColumnNames.Count == 0)
        {
            return null;
        }

        IReadOnlyList<string> columns = [.. ColumnNames];
        var types = ColumnTypes();
        var table = InsertTargetTable;
        var announce = rows.Count >= CopyProgressRows;
        if (announce)
        {
            Status = Strings.Results_Copying(RowLabel(rows.Count));
        }

        var text = await Task.Run(() => FormatRows(format, table, columns, rows, spreadsheetSafe, MaxCopyChars, types));
        if (text is null)
        {
            Status = Strings.Results_NotCopied(RowLabel(rows.Count), MaxCopyChars / (1024 * 1024));
        }
        else if (announce)
        {
            Status = Strings.Results_Copied(RowLabel(rows.Count));
        }

        return text;
    }

    /// <summary>
    /// <paramref name="rows"/> as clipboard text in <paramref name="format"/>, or null past
    /// <paramref name="maxChars"/>. Pure; <see cref="CopyRowsAsync"/> runs it on the thread pool.
    /// </summary>
    public static string? FormatRows(
        CopyFormat format, string insertTable, IReadOnlyList<string> columns, IReadOnlyList<object?[]> rows,
        bool spreadsheetSafe, int maxChars, IReadOnlyList<string?>? columnTypes = null)
    {
        try
        {
            if (format == CopyFormat.Json)
            {
                // UTF-8: at most three bytes for a UTF-16 unit, one for the common case.
                using var stream = new CappedMemoryStream(3L * maxChars);
                ResultExporter.WriteJson(stream, columns, rows, columnTypes);
                var json = System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
                return json.Length > maxChars ? null : json;
            }

            using var writer = new CappedStringWriter(maxChars);
            switch (format)
            {
                case CopyFormat.Tsv:
                    ResultExporter.WriteTsv(writer, columns, rows, spreadsheetSafe, columnTypes);
                    break;
                case CopyFormat.Csv:
                    ResultExporter.WriteCsv(writer, columns, rows, spreadsheetSafe, columnTypes);
                    break;
                case CopyFormat.Markdown:
                    ResultExporter.WriteMarkdown(writer, columns, rows, columnTypes);
                    break;
                case CopyFormat.Insert:
                    ResultExporter.WriteInsert(writer, insertTable, columns, rows, columnTypes);
                    break;
            }

            return writer.ToString();
        }
        catch (CopyTooLargeException)
        {
            return null;
        }
    }

    private sealed class CopyTooLargeException : Exception;

    // Stops a copy at its limit instead of building the whole text first.
    private sealed class CappedStringWriter(int maxChars) : StringWriter(System.Globalization.CultureInfo.InvariantCulture)
    {
        private void Reserve(int count)
        {
            if (GetStringBuilder().Length + (long)count > maxChars)
            {
                throw new CopyTooLargeException();
            }
        }

        public override void Write(char value)
        {
            Reserve(1);
            base.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            Reserve(count);
            base.Write(buffer, index, count);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            Reserve(buffer.Length);
            base.Write(buffer);
        }

        public override void Write(string? value)
        {
            Reserve(value?.Length ?? 0);
            base.Write(value);
        }

        public override void WriteLine(ReadOnlySpan<char> buffer)
        {
            Reserve(buffer.Length + CoreNewLine.Length);
            base.WriteLine(buffer);
        }
    }

    private sealed class CappedMemoryStream(long maxBytes) : MemoryStream
    {
        private void Reserve(int count)
        {
            if (Length + count > maxBytes)
            {
                throw new CopyTooLargeException();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Reserve(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Reserve(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Reserve(1);
            base.WriteByte(value);
        }
    }

    private string InsertTargetTable => EditContext is { } ctx
        ? $"{ResultExporter.QuoteIdentifier(ctx.Schema)}.{ResultExporter.QuoteIdentifier(ctx.Table)}"
        : "table_name";
}
