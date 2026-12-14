using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PgNimbus.Core.Localization;
using PgNimbus.Core.Query;

namespace PgNimbus.App.ViewModels;

/// <summary>
/// Owns the saved-query list and run history, persisting both through their
/// respective stores. It is deliberately a store-with-a-list and not the thing
/// that decides <em>what</em> gets saved: <see cref="MainViewModel"/> owns the
/// active tab, so it resolves the SQL and the name and calls
/// <see cref="SaveQuery"/>. Loading always lands in a new tab, via the callback
/// the host supplies (UI design rule 3). History recording is driven by
/// <see cref="RecordExecution"/>, which callers wire up to each tab's
/// <see cref="QueryViewModel.Executed"/> event, since there can be more than
/// one open tab at a time.
/// </summary>
public sealed partial class SavedQueriesViewModel : ObservableObject
{
    private readonly SavedQueryStore _savedQueryStore;
    private readonly QueryHistoryStore _historyStore;
    private readonly Action<string?, string> _openInNewTab;
    private readonly Func<string?> _getConnectionLabel;

    /// <summary>Case-insensitive substring filter over the history entries' SQL.</summary>
    [ObservableProperty]
    private string _historyFilter = string.Empty;

    /// <summary>When on, only entries recorded against the current connection show.</summary>
    [ObservableProperty]
    private bool _scopeHistoryToConnection;

    /// <summary>Where the saved-query list is written. Exposed so tests can prove it isn't the user's real file.</summary>
    public SavedQueryStore SavedQueryStore => _savedQueryStore;

    /// <summary>Where the run history is written. Exposed for the same reason as <see cref="SavedQueryStore"/>.</summary>
    public QueryHistoryStore HistoryStore => _historyStore;

    public ObservableCollection<SavedQuery> SavedQueries { get; } = [];

    /// <summary>
    /// The full history, most recent first — the source of truth the filtered view derives from.
    /// Changed with one notification per operation: every change rebuilds <see cref="FilteredHistory"/>,
    /// and Clear History removing entries one at a time rebuilt it once per entry.
    /// </summary>
    public RangeObservableCollection<QueryHistoryEntry> History { get; } = [];

    /// <summary>What the history list actually shows: filter + scope applied, pinned entries floated to the top.</summary>
    public RangeObservableCollection<QueryHistoryEntry> FilteredHistory { get; } = [];

    /// <summary>
    /// The history file write last queued (writes run off the UI thread, in order).
    /// Completed when nothing is pending; tests await it before reading the file.
    /// </summary>
    public Task PendingHistoryWrite { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Completed once <see cref="History"/> holds what the file held: at once for a
    /// small file, and after a read on the thread pool for a large one
    /// (<see cref="QueryHistoryStore.LoadsInline"/>). Runs are recorded meanwhile.
    /// </summary>
    public Task HistoryLoaded { get; } = Task.CompletedTask;

    /// <summary>True while a large history file is still being read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHistoryEmptyHint))]
    private bool _isHistoryLoading;

    // What the user did to the list before the file's part of it arrived, applied to
    // that part when it does. Until then the list is not the history, so nothing may
    // write it over the file.
    private bool _clearedWhileLoading;
    private bool _saveWhenLoaded;

    /// <summary>
    /// The label ("host/database") of the connection this window is on. A
    /// history row names its connection only when it is a different one.
    /// </summary>
    public string? CurrentConnection => _getConnectionLabel();

    /// <summary>
    /// Bumped on every change of language. A history row's "Yesterday 13:41" and
    /// "Ran … on …" are composed per row by converters; this is the input that makes
    /// them run again (the stored summary part stays as it was written).
    /// </summary>
    public int LanguageStamp { get; private set; }

    /// <summary>Drives the empty-state hint under an empty saved-queries list.</summary>
    public bool HasNoSavedQueries => SavedQueries.Count == 0;

    /// <summary>
    /// Whether <see cref="RecordExecution"/> files anything (the Preferences
    /// page's "Record query history", persisted as
    /// <c>AppSettings.RecordQueryHistory</c>). Off, nothing new reaches the
    /// list or the file; what is already there stays until Clear History.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHistoryOff), nameof(ShowHistoryEmptyHint))]
    private bool _recordHistory = true;

    private readonly Action<bool>? _persistRecordHistory;

    /// <summary>Drives the line that says why no new queries appear in the history.</summary>
    public bool IsHistoryOff => !RecordHistory;

    /// <summary>Drives the empty-state hint under an empty history list.</summary>
    public bool HasNoHistory => History.Count == 0;

    /// <summary>
    /// The "queries you run will appear here" hint: only while history is
    /// being recorded, since with it off they won't, and <see cref="IsHistoryOff"/>'s
    /// line says so instead; and not while the file is still being read.
    /// </summary>
    public bool ShowHistoryEmptyHint => HasNoHistory && RecordHistory && !IsHistoryLoading;

    /// <summary>True when history exists but the filter/scope hides all of it — drives a "no matches" hint.</summary>
    public bool HasNoHistoryMatches => History.Count > 0 && FilteredHistory.Count == 0;

    public SavedQueriesViewModel(
        SavedQueryStore savedQueryStore,
        QueryHistoryStore historyStore,
        Action<string?, string> openInNewTab,
        Func<string?>? getConnectionLabel = null,
        bool recordHistory = true,
        Action<bool>? persistRecordHistory = null)
    {
        Localizer.WhenChanged(this, static vm =>
        {
            vm.LanguageStamp++;
            vm.OnPropertyChanged(nameof(LanguageStamp));
        });
        _savedQueryStore = savedQueryStore;
        _historyStore = historyStore;
        _openInNewTab = openInNewTab;
        _getConnectionLabel = getConnectionLabel ?? (() => null);
        _recordHistory = recordHistory;
        _persistRecordHistory = persistRecordHistory;

        foreach (var saved in _savedQueryStore.Load())
        {
            SavedQueries.Add(saved);
        }

        var loadsInline = _historyStore.LoadsInline;
        if (loadsInline)
        {
            History.ReplaceAll(_historyStore.Load());
        }

        SavedQueries.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoSavedQueries));
        History.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoHistory));
            OnPropertyChanged(nameof(ShowHistoryEmptyHint));
            ApplyHistoryFilter();
        };
        ApplyHistoryFilter();

        if (!loadsInline)
        {
            _isHistoryLoading = true;
            HistoryLoaded = LoadHistoryAsync();
        }
    }

    private async Task LoadHistoryAsync()
    {
        var loaded = await _historyStore.LoadInBackground().ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => TakeLoadedHistory(loaded));
    }

    // The runs recorded while the file was read are newer than anything in it, and
    // their own writes were queued behind the read, so they are not in it either.
    private void TakeLoadedHistory(IReadOnlyList<QueryHistoryEntry> loaded)
    {
        var kept = _clearedWhileLoading ? loaded.Where(e => e.Pinned) : loaded;
        History.ReplaceAll(QueryHistoryStore.Trim([.. History, .. kept]));
        IsHistoryLoading = false; // after the list has them: the empty hint reads both
        if (_saveWhenLoaded)
        {
            SaveHistory();
        }
    }

    // Writes the list over the file, once the list is the whole history.
    private void SaveHistory()
    {
        if (IsHistoryLoading)
        {
            _saveWhenLoaded = true;
            return;
        }

        PendingHistoryWrite = _historyStore.SaveInBackground([.. History]);
    }

    /// <summary>
    /// Files an executed statement in the history, unless the user turned
    /// history off (<see cref="RecordHistory"/>). Nothing in the Roles &amp;
    /// Permissions window routes a PASSWORD literal through a query tab (see
    /// <c>SecurityEditor</c>), but a user can always type
    /// <c>ALTER ROLE … PASSWORD 'x'</c> into the editor themselves. The entry
    /// (its text and its result line) is redacted here as well as in
    /// <see cref="QueryHistoryStore"/> (which redacts everything it writes)
    /// because the in-memory list is what the sidebar shows and what Save
    /// writes back.
    /// </summary>
    public void RecordExecution(QueryHistoryEntry entry)
    {
        if (!RecordHistory)
        {
            return;
        }

        entry = QueryHistoryStore.Redact(entry with { Connection = _getConnectionLabel() });
        History.ReplaceAll(QueryHistoryStore.Trim([entry, .. History]));
        PendingHistoryWrite = _historyStore.AppendInBackground(entry);
    }

    partial void OnRecordHistoryChanged(bool value) => _persistRecordHistory?.Invoke(value);

    partial void OnHistoryFilterChanged(string value) => ApplyHistoryFilter();

    partial void OnScopeHistoryToConnectionChanged(bool value) => ApplyHistoryFilter();

    private void ApplyHistoryFilter()
    {
        var scope = ScopeHistoryToConnection ? _getConnectionLabel() : null;
        var matches = History.Where(e =>
                (scope is null || e.Connection == scope) &&
                (HistoryFilter.Length == 0 || e.Sql.Contains(HistoryFilter, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Pinned)
            .ToList();

        FilteredHistory.ReplaceAll(matches);
        OnPropertyChanged(nameof(HasNoHistoryMatches));
    }

    [RelayCommand]
    private void ClearHistoryFilter() => HistoryFilter = string.Empty;

    /// <summary>Pins/unpins an entry: pinned ones float to the top and survive both the size cap and Clear.</summary>
    [RelayCommand]
    private void TogglePin(QueryHistoryEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        var index = History.IndexOf(entry);
        if (index < 0)
        {
            return;
        }

        History[index] = entry with { Pinned = !entry.Pinned };
        SaveHistory();
    }

    /// <summary>The entry with this id, or null if it has since been deleted.</summary>
    public SavedQuery? FindById(Guid id) => SavedQueries.FirstOrDefault(q => q.Id == id);

    /// <summary>
    /// The entry going by <paramref name="name"/>, or null. Case-insensitive,
    /// because "Daily report" and "daily report" being two rows in a list a
    /// person reads by eye is a bug, not a feature — the save dialog uses this
    /// to offer an overwrite instead of silently making the second one.
    /// </summary>
    public SavedQuery? FindByName(string name) =>
        SavedQueries.FirstOrDefault(q => string.Equals(q.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Writes <paramref name="sql"/> into the list under <paramref name="name"/>
    /// and returns the entry. When <paramref name="overwriteId"/> names a row
    /// that is still there, that row is replaced in place — same id, same
    /// position — so a tab that saves repeatedly updates one entry instead of
    /// growing a pile of duplicates. Anything else appends.
    /// </summary>
    public SavedQuery SaveQuery(string name, string sql, Guid? overwriteId = null)
    {
        var trimmed = name.Trim();
        var index = overwriteId is { } id ? IndexOfId(id) : -1;

        if (index >= 0)
        {
            var updated = SavedQueries[index] with { Name = trimmed, Sql = sql, UpdatedAt = DateTimeOffset.Now };
            SavedQueries[index] = updated;
            _savedQueryStore.Save(SavedQueries);
            return updated;
        }

        var saved = new SavedQuery(Guid.NewGuid(), trimmed, sql, DateTimeOffset.Now);
        SavedQueries.Add(saved);
        _savedQueryStore.Save(SavedQueries);
        return saved;
    }

    /// <summary>Renames an entry in place, leaving its SQL and id alone.</summary>
    public void RenameSavedQuery(SavedQuery query, string name)
    {
        var trimmed = name.Trim();
        var index = IndexOfId(query.Id);
        if (index < 0 || trimmed.Length == 0)
        {
            return;
        }

        SavedQueries[index] = SavedQueries[index] with { Name = trimmed, UpdatedAt = DateTimeOffset.Now };
        _savedQueryStore.Save(SavedQueries);
    }

    private int IndexOfId(Guid id)
    {
        for (var i = 0; i < SavedQueries.Count; i++)
        {
            if (SavedQueries[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    [RelayCommand]
    private void DeleteSavedQuery(SavedQuery? query)
    {
        if (query is null)
        {
            return;
        }

        SavedQueries.Remove(query);
        _savedQueryStore.Save(SavedQueries);
    }

    // Loading always lands in a fresh tab: it must never overwrite whatever the
    // active tab holds (double-click on a list item takes the same path).
    [RelayCommand]
    private void LoadSavedQuery(SavedQuery? query)
    {
        if (query is not null)
        {
            _openInNewTab(query.Name, query.Sql);
        }
    }

    [RelayCommand]
    private void LoadHistoryEntry(QueryHistoryEntry? entry)
    {
        if (entry is not null)
        {
            _openInNewTab(null, entry.Sql);
        }
    }

    /// <summary>Clears the history except pinned entries — pinning is the "keep this" signal.</summary>
    [RelayCommand]
    private void ClearHistory()
    {
        _clearedWhileLoading = IsHistoryLoading;
        History.ReplaceAll([.. History.Where(e => e.Pinned)]);
        SaveHistory();
    }
}
