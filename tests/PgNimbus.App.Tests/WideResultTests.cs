using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PgNimbus.App.Converters;
using PgNimbus.App.ViewModels;
using PgNimbus.Core.Query;
using PgNimbus.Core.Schema;
using PgNimbus.Screenshot;

namespace PgNimbus.App.Tests;

/// <summary>
/// What made a 300-column result quick to show (docs/dev/design/ui-thread-audit.md,
/// round 2), as counts: the DataGrid builds a cell for every column of every row on
/// screen, so what each of them is made of is the cost. And as looks: the results grid
/// draws its cells and headers with fewer elements than Fluent's, which is only right
/// while nobody can see the difference.
/// </summary>
public class WideResultTests
{
    private static (Window Window, MainViewModel Vm, DataGrid Grid) Show(int columns, int rows = 40)
    {
        var (window, vm) = Scenarios.Shell();
        Ui.Show(window);
        Seed(vm.ActiveTab, columns, rows);
        Ui.Settle();
        return (window, vm, window.GetVisualDescendants().OfType<DataGrid>().First(g => g.Name == "ResultsGrid"));
    }

    private static void Seed(QueryViewModel tab, int columns, int rows) => tab.SeedResult(
        [.. Enumerable.Range(0, columns).Select(c => new ColumnInfo($"c{c}", "text", typeof(string)))],
        [.. Enumerable.Range(0, rows).Select(r => Enumerable.Range(0, columns).Select(c => (object?)$"v{r}.{c}").ToArray())]);

    private static List<DataGridCell> CellsOfRow(DataGrid grid, int row) =>
        [.. grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == row).GetVisualDescendants().OfType<DataGridCell>()];

    [Test]
    public async Task Off_screen_cells_hold_nothing_until_they_are_scrolled_to()
    {
        await Ui.Run(async () =>
        {
            var (window, _, grid) = Show(columns: 120);

            // The grid measures the whole first row, to size the columns; every other
            // row fills only what is on screen.
            var row = CellsOfRow(grid, 2);
            await Assert.That(row.Count).IsGreaterThanOrEqualTo(120);
            var filled = row.Count(c => c.Content is not null);
            await Assert.That(filled).IsGreaterThan(5);
            await Assert.That(filled).IsLessThan(60);

            grid.ScrollIntoView(grid.ItemsSource!.Cast<object>().ElementAt(2), grid.Columns[110]);
            Ui.Settle();
            var gridRow = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == 2);
            var text = (TextBlock)grid.Columns[110].GetCellContent(gridRow)!;
            await Assert.That(text.Text).IsEqualTo("v2.110");
            await Assert.That(text.IsEffectivelyVisible).IsTrue();

            // Rows are reused for other rows as the grid scrolls down, and a cell first
            // shown after that has to read its row's new data.
            grid.ScrollIntoView(grid.ItemsSource!.Cast<object>().ElementAt(39), grid.Columns[60]);
            Ui.Settle();
            gridRow = grid.GetVisualDescendants().OfType<DataGridRow>().First(r => r.Index == 39);
            await Assert.That(((TextBlock)grid.Columns[60].GetCellContent(gridRow)!).Text).IsEqualTo("v39.60");

            window.Close();
        });
    }

    [Test]
    public async Task The_previous_result_s_rows_are_gone_before_the_new_columns_arrive()
    {
        await Ui.Run(async () =>
        {
            var (window, vm, _) = Show(columns: 5);
            var tab = vm.ActiveTab;
            await Assert.That(tab.Rows.Count).IsEqualTo(40);

            // A column added to a grid that has rows adds a cell to each of them.
            var rowsThen = new List<int>();
            tab.ColumnNames.CollectionChanged += (_, _) => rowsThen.Add(tab.Rows.Count);
            Seed(tab, columns: 6, rows: 30);

            await Assert.That(rowsThen.Count).IsEqualTo(1);
            await Assert.That(rowsThen[0]).IsEqualTo(0);
            await Assert.That(tab.Rows.Count).IsEqualTo(30);

            window.Close();
        });
    }

    [Test]
    public async Task An_edit_context_changes_the_header_tooltips_and_keeps_the_headers()
    {
        await Ui.Run(async () =>
        {
            var (window, vm, grid) = Show(columns: 3);
            var before = grid.Columns.Select(c => c.Header).ToList();

            vm.ActiveTab.EditContext = new EditableTableContext("public", "t", ["c0"],
                [new ColumnDetail("c0", "text", NotNull: true, IsPrimaryKey: true), new ColumnDetail("c1", "mood", NotNull: false, IsPrimaryKey: false) { EnumLabels = ["sad", "ok"], Editor = ColumnValueEditor.Enum }]);
            Ui.Settle();

            await Assert.That(grid.Columns[0].Header).IsSameReferenceAs(before[0]);
            await Assert.That((string?)ToolTip.GetTip((Control)grid.Columns[0].Header!)).Contains("primary key");
            await Assert.That(grid.Columns[2].Header).IsSameReferenceAs(before[2]);

            // Only the catalog knows an enum for one, and it has an icon of its own.
            await Assert.That(grid.Columns[1].Header).IsNotSameReferenceAs(before[1]);
            var icon = ((Panel)grid.Columns[1].Header!).Children.OfType<TypeIcon>().Single();
            await Assert.That(icon.Data).IsSameReferenceAs(PgTypeVisuals.IconFor(PgTypeCategory.Enum));

            window.Close();
        });
    }

    /// <summary>
    /// The grid's own cell and header templates against the ones they were flattened
    /// from, in every state either draws: what each leaves on screen, where, in which
    /// brush. It fails when an Avalonia update changes Fluent's, too, which is when ours
    /// needs the same change.
    /// </summary>
    [Test]
    public async Task Cells_and_headers_draw_what_Fluent_s_do_in_every_state()
    {
        await Ui.Run(async () =>
        {
            var ours = States(fluent: false);
            var fluents = States(fluent: true);

            foreach (var (state, drawn) in ours)
            {
                await Assert.That(drawn).IsEqualTo(fluents[state]).Because($"the {state} state should look the same");
            }

            // And each state did change something, or the comparison above says nothing.
            var states = ours.Values.ToList();
            for (var i = 1; i < states.Count; i++)
            {
                await Assert.That(states[i]).IsNotEqualTo(states[i - 1]);
            }
        });
    }

    private static Dictionary<string, string> States(bool fluent)
    {
        var (window, vm) = Scenarios.Shell();
        Ui.Show(window);
        var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.Name == "ResultsGrid");
        if (fluent)
        {
            grid.CellTheme = null;
            grid.ColumnHeaderTheme = null;
        }

        // Built afresh, so every cell and header has the theme just chosen.
        Seed(vm.ActiveTab, columns: 12, rows: 40);
        Ui.Settle();

        var states = new Dictionary<string, string>();
        void Take(string state)
        {
            Ui.Settle();
            states[state] = Drawn(grid);
        }

        Point At(Visual visual) => visual.TranslatePoint(new Point(30, 10), window)!.Value;
        var header = grid.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => h.Content is Control { Tag: 1 });
        var other = grid.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => h.Content is Control { Tag: 2 });
        Take("plain");

        var cell = CellsOfRow(grid, 3)[2];
        window.MouseDown(At(cell), MouseButton.Left);
        window.MouseUp(At(cell), MouseButton.Left);
        window.MouseMove(default);
        Take("current cell");

        window.MouseMove(At(header));
        Take("header hovered");
        window.MouseDown(At(header), MouseButton.Left);
        Take("header pressed");
        window.MouseUp(At(header), MouseButton.Left);
        Take("sorted ascending");
        window.MouseDown(At(header), MouseButton.Left);
        window.MouseUp(At(header), MouseButton.Left);
        Take("sorted descending");
        other.Focusable = true;
        other.Focus(NavigationMethod.Tab);
        Take("header focused");

        window.Close();
        Ui.Settle();
        return states;
    }

    // One line per element under a cell or a header that puts anything on screen.
    private static string Drawn(DataGrid grid)
    {
        static string? Paint(IBrush? brush) => brush is ISolidColorBrush { Color.A: > 0, Opacity: > 0 } solid ? $"{solid.Color}/{solid.Opacity}" : null;

        var lines = new List<string>();
        foreach (var visual in grid.GetVisualDescendants().Where(v => v.IsEffectivelyVisible))
        {
            if (visual.FindAncestorOfType<DataGridCell>(includeSelf: true) is null
                && visual.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is null)
            {
                continue;
            }

            var what = visual switch
            {
                TextBlock text => $"text {text.Text} {Paint(text.Foreground)} {text.FontSize} {text.FontWeight}",
                TypeIcon icon => $"icon {Paint(icon.GetValue(TextElement.ForegroundProperty))}",
                Shape shape when Paint(shape.Fill) is not null || Paint(shape.Stroke) is not null =>
                    $"shape {shape.GetType().Name} {Paint(shape.Fill)} {Paint(shape.Stroke)} {shape.StrokeThickness} {(shape as Avalonia.Controls.Shapes.Path)?.Data?.Bounds}",
                Border border when Paint(border.Background) is { } fill => $"fill {fill}",
                Panel panel when Paint(panel.Background) is { } fill => $"fill {fill}",
                _ => null,
            };
            if (what is not null)
            {
                lines.Add($"{visual.TranslatePoint(default, grid)} {visual.Bounds.Size} {what}");
            }
        }

        return string.Join("\n", lines.Order(StringComparer.Ordinal));
    }
}
