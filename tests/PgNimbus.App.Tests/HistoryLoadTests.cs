using PgNimbus.App.ViewModels;
using PgNimbus.Core.Query;
using PgNimbus.Screenshot;

namespace PgNimbus.App.Tests;

/// <summary>
/// A history of megabytes is read off the UI thread (docs/dev/design/ui-thread-audit.md,
/// round 2), so for a moment the sidebar's list is not the history yet. What the user
/// does in that moment must neither be lost when the file's entries arrive nor be
/// written over them.
/// </summary>
public class HistoryLoadTests
{
    private static string HistoryFile() => Path.Combine(IsolatedAppData.NewDirectory("history-load"), "history.json");

    private static QueryHistoryEntry Entry(string sql, bool pinned = false) =>
        new(sql, DateTimeOffset.UtcNow, 1, "1 row") { Pinned = pinned };

    // Newest first, as the file holds them: one script over the inline limit, three
    // ordinary entries, the middle one pinned.
    private static string LargeFile()
    {
        var path = HistoryFile();
        var script = string.Concat(Enumerable.Repeat("INSERT INTO t VALUES (1);\n", 4_000));
        new QueryHistoryStore(path).Save([Entry("SELECT 'old 1';"), Entry("SELECT 'old 2';", pinned: true), Entry("SELECT 'old 3';"), Entry(script)]);
        return path;
    }

    private static SavedQueriesViewModel Open(string path) =>
        new(new SavedQueryStore(Path.ChangeExtension(path, ".saved")), new QueryHistoryStore(path), (_, _) => { });

    private static string[] Short(IEnumerable<QueryHistoryEntry> entries) => [.. entries.Select(e => e.Sql[..Math.Min(e.Sql.Length, 15)])];

    private static async Task SameOrder(IEnumerable<QueryHistoryEntry> entries, params string[] expected) =>
        await Assert.That(string.Join("|", Short(entries))).IsEqualTo(string.Join("|", expected));

    [Test]
    public async Task A_small_file_is_there_at_once()
    {
        await Ui.Run(async () =>
        {
            var path = HistoryFile();
            new QueryHistoryStore(path).Save([Entry("SELECT 1;"), Entry("SELECT 2;")]);
            var history = Open(path);

            await Assert.That(history.IsHistoryLoading).IsFalse();
            await SameOrder(history.History, "SELECT 1;", "SELECT 2;");

            var none = Open(HistoryFile());
            await Assert.That(none.ShowHistoryEmptyHint).IsTrue();
        });
    }

    [Test]
    public async Task A_large_file_arrives_later_in_one_change_and_the_empty_hint_waits_for_it()
    {
        await Ui.Run(async () =>
        {
            var history = Open(LargeFile());
            await Assert.That(history.IsHistoryLoading).IsTrue();
            await Assert.That(history.History.Count).IsEqualTo(0);
            await Assert.That(history.ShowHistoryEmptyHint).IsFalse();

            var changes = 0;
            var hintShown = false;
            history.FilteredHistory.CollectionChanged += (_, _) => changes++;
            history.PropertyChanged += (_, _) => hintShown |= history.ShowHistoryEmptyHint;
            await history.HistoryLoaded;

            await Assert.That(history.IsHistoryLoading).IsFalse();
            await Assert.That(changes).IsEqualTo(1);
            await Assert.That(hintShown).IsFalse();
            await SameOrder(history.History, "SELECT 'old 1';", "SELECT 'old 2';", "SELECT 'old 3';", "INSERT INTO t V");
        });
    }

    [Test]
    public async Task A_run_recorded_before_the_file_is_read_stays_first_in_the_list_and_the_file()
    {
        await Ui.Run(async () =>
        {
            var path = LargeFile();
            var history = Open(path);
            history.RecordExecution(Entry("SELECT 'new';"));
            await SameOrder(history.History, "SELECT 'new';");

            await history.HistoryLoaded;
            await history.PendingHistoryWrite;

            string[] expected = ["SELECT 'new';", "SELECT 'old 1';", "SELECT 'old 2';", "SELECT 'old 3';", "INSERT INTO t V"];
            await SameOrder(history.History, expected);
            await SameOrder(new QueryHistoryStore(path).Load(), expected);
        });
    }

    [Test]
    public async Task A_pin_before_the_file_is_read_does_not_write_the_short_list_over_it()
    {
        await Ui.Run(async () =>
        {
            var path = LargeFile();
            var history = Open(path);
            history.RecordExecution(Entry("SELECT 'new';"));
            history.TogglePinCommand.Execute(history.History[0]);

            await history.HistoryLoaded;
            await history.PendingHistoryWrite;

            var file = new QueryHistoryStore(path).Load();
            await SameOrder(file, "SELECT 'new';", "SELECT 'old 1';", "SELECT 'old 2';", "SELECT 'old 3';", "INSERT INTO t V");
            await Assert.That(file[0].Pinned).IsTrue();
        });
    }

    [Test]
    public async Task Clear_before_the_file_is_read_clears_the_file_s_entries_too()
    {
        await Ui.Run(async () =>
        {
            var path = LargeFile();
            var history = Open(path);
            history.RecordExecution(Entry("SELECT 'cleared';"));
            history.ClearHistoryCommand.Execute(null);
            history.RecordExecution(Entry("SELECT 'after';"));

            await history.HistoryLoaded;
            await history.PendingHistoryWrite;

            string[] expected = ["SELECT 'after';", "SELECT 'old 2';"];
            await SameOrder(history.History, expected);
            await SameOrder(new QueryHistoryStore(path).Load(), expected);
        });
    }
}
