using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PgNimbus.App.Converters;
using PgNimbus.Core.Localization;
using PgNimbus.Core.Schema;

namespace PgNimbus.App;

/// <summary>
/// A results-grid text column that dims cells whose underlying value is SQL
/// NULL, so the "NULL" placeholder text (see <see cref="RowIndexConverter"/>)
/// reads as a marker rather than data. The display element's DataContext is
/// the row array, so a plain style can't see the cell value - the opacity
/// binding has to be attached per generated element.
/// The column also renders type-aware: given its resolved
/// <see cref="PgTypeCategory"/> it right-aligns and mono-fonts numeric cells
/// (so digits line up) and draws a centered check/cross icon for booleans
/// instead of the literal "true"/"false" — for every result set, not just
/// editable ones.
/// When the result maps to an editable table, the column also knows its
/// Postgres type (via <paramref name="editorMeta"/>) and generates a
/// type-appropriate cell editor: a dropdown of pg_enum labels for enum
/// columns, a checkbox for booleans, a calendar picker for date/timestamp.
/// Everything else keeps the stock TextBox. The editors are initialized from
/// the row value here; MainWindow reads the edited value back at commit time
/// (see its OnCellEditEnding), so none of them need a two-way binding.
/// </summary>
public sealed class ResultTextColumn : DataGridTextColumn
{
    // Drawn at roughly cap height so the icon reads as one line of text rather
    // than as a control sitting inside the row.
    private const double BoolIconSize = 13;

    private readonly int _index;
    private readonly AvaloniaProperty? _defaultBindingTarget;
    private ColumnDetail? _editorMeta;
    private PgTypeCategory _category;

    public ResultTextColumn(int index, ColumnDetail? editorMeta = null, PgTypeCategory category = PgTypeCategory.Other)
    {
        _index = index;
        _defaultBindingTarget = BindingTarget;
        _editorMeta = editorMeta;
        _category = category;
        ApplyEditorBindingTarget();
    }

    /// <summary>
    /// Takes an edit context's metadata for this column in place: the editors
    /// it generates change, the cells already on screen don't. False, and nothing
    /// changed, when the cells would draw differently (a boolean or numeric column
    /// becoming something else), which only a rebuild can show.
    /// </summary>
    /// <remarks>
    /// The edit context arrives after the rows, and rebuilding every column for it
    /// re-created every realized cell: for a 1,000-column result, seconds.
    /// </remarks>
    public bool TryUpdateMetadata(ColumnDetail? editorMeta, PgTypeCategory category)
    {
        if (DrawsAs(category) != DrawsAs(_category))
        {
            return false;
        }

        _editorMeta = editorMeta;
        _category = category;
        ApplyEditorBindingTarget();
        return true;
    }

    // The categories GenerateElement draws differently from plain text.
    private static int DrawsAs(PgTypeCategory category) => category switch
    {
        PgTypeCategory.Boolean => 1,
        PgTypeCategory.Numeric => 2,
        _ => 0,
    };

    private void ApplyEditorBindingTarget()
    {
        // The base class binds the column's display Binding (the row→text
        // converter) to BindingTarget on whatever editing element we
        // generate. The display text means nothing to these editors —
        // their state is set from the raw row value in
        // GenerateEditingElementDirect — so park that binding on Tag.
        BindingTarget = _editorMeta?.Editor is ColumnValueEditor.Boolean or ColumnValueEditor.Enum
            or ColumnValueEditor.Date or ColumnValueEditor.Timestamp
            ? Control.TagProperty
            : _defaultBindingTarget;
    }

    /// <summary>
    /// The cell's text or icon, built when the cell is first shown. The grid makes a
    /// cell for every column of every row on screen and hides the ones outside the
    /// viewport, which on a wide result is nearly all of them; a hidden cell is never
    /// measured, so it never gets its template, and that is the moment the content is
    /// made. Null until then, which is what the grid takes for an empty cell.
    /// </summary>
    protected override Control GenerateElement(DataGridCell cell, object dataItem)
    {
        // A cell that has its template is on screen: the grid asks again when an edit
        // ends, and shows what it gets at once.
        if (cell.GetVisualChildren().Any())
        {
            return CreateElement(cell, dataItem);
        }

        cell.TemplateApplied += OnCellFirstShown;
        return null!;
    }

    private void OnCellFirstShown(object? sender, TemplateAppliedEventArgs e)
    {
        var cell = (DataGridCell)sender!;
        cell.TemplateApplied -= OnCellFirstShown;
        // An edit started on a cell never shown before has put its editor here.
        cell.Content ??= CreateElement(cell, cell.DataContext!);
    }

    // The Binding has an empty Path - it passes the row array straight to the
    // converter and never resolves a member by name, so the reflection/dynamic
    // code the analyzers warn about is never exercised. Safe under trimming/AOT.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Pathless binding uses a converter only; no reflection member access.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Pathless binding uses a converter only; no dynamic code.")]
    private Control CreateElement(DataGridCell cell, object dataItem)
    {
        // Boolean cells read as a check/cross icon rather than "true"/"false".
        if (_category == PgTypeCategory.Boolean)
        {
            return GenerateBooleanElement();
        }

        var element = base.GenerateElement(cell, dataItem);
        element.Bind(Visual.OpacityProperty, new Binding
        {
            Converter = new NullCellOpacityConverter(_index),
        });

        // Numeric cells right-align and use the mono font (the shared `mono`
        // class, the same face as the SQL editor) so digits line up and
        // magnitudes are comparable down the column.
        if (_category == PgTypeCategory.Numeric && element is TextBlock text)
        {
            text.TextAlignment = TextAlignment.Right;
            text.Classes.Add("mono");
        }

        return element;
    }

    /// <summary>
    /// The check/cross icon and the "NULL" placeholder share one cell: exactly
    /// one of them ever has content, so they overlap in a single-cell Panel and
    /// both centre themselves in it. The icon is a drawn geometry rather than a
    /// ✓/✗ text glyph because those two dingbats resolve to different fallback
    /// fonts on most platforms, which left the cross riding high above the row's
    /// centre while the check sat on the text baseline.
    /// </summary>
    // Pathless converter bindings, same as GenerateElement's — no reflection.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Pathless binding uses a converter only; no reflection member access.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Pathless binding uses a converter only; no dynamic code.")]
    private Control GenerateBooleanElement()
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = BoolIconSize,
            Height = BoolIconSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.Bind(Avalonia.Controls.Shapes.Path.DataProperty, new Binding
        {
            Converter = new BoolCellIconConverter(_index),
        });
        // Shape.Fill is not an inherited property, so take the cell's text
        // colour (which the row's selected/unselected states retint) explicitly.
        icon.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, icon.GetObservable(TextElement.ForegroundProperty));

        var text = new TextBlock
        {
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Bind(TextBlock.TextProperty, new Binding { Converter = new BoolCellTextConverter(_index) });

        var cell = new Panel { Children = { icon, text } };
        cell.Bind(Visual.OpacityProperty, new Binding { Converter = new NullCellOpacityConverter(_index) });
        return cell;
    }

    protected override Control GenerateEditingElementDirect(DataGridCell cell, object dataItem)
    {
        var value = dataItem is object?[] row && _index < row.Length ? row[_index] : null;

        switch (_editorMeta?.Editor)
        {
            case ColumnValueEditor.Boolean:
                // A NULL cell starts unchecked-indeterminate; committing with
                // no click writes nothing (MainWindow skips a null IsChecked).
                return new CheckBox
                {
                    IsChecked = value as bool?,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };

            case ColumnValueEditor.Enum:
                return new ComboBox
                {
                    ItemsSource = _editorMeta.EnumLabels,
                    SelectedItem = value?.ToString(),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };

            case ColumnValueEditor.Date:
                return new CalendarDatePicker
                {
                    SelectedDate = ToDateTime(value),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };

            case ColumnValueEditor.Timestamp:
            {
                var timestamp = ToDateTime(value);
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Focusable = true,
                    Children =
                    {
                        new CalendarDatePicker { SelectedDate = timestamp?.Date },
                        new TextBox
                        {
                            Text = timestamp?.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                            PlaceholderText = Strings.Results_TimePlaceholder,
                            MinWidth = 84,
                        },
                    },
                };
            }

            default:
                return base.GenerateEditingElementDirect(cell, dataItem);
        }
    }

    protected override object? PrepareCellForEdit(Control editingElement, RoutedEventArgs editingEventArgs)
        // The TextBox path keeps the stock prepare (select-all etc.); the
        // typed editors were fully initialized at generate time, and with
        // one-way column bindings there is no unedited value to hand back.
        => editingElement is TextBox ? base.PrepareCellForEdit(editingElement, editingEventArgs) : null;

    protected override void CancelCellEdit(Control editingElement, object uneditedValue)
    {
        if (editingElement is TextBox)
        {
            base.CancelCellEdit(editingElement, uneditedValue);
        }

        // Typed editors never wrote into the row (their value is read only at
        // commit), so cancelling has nothing to restore.
    }

    private static DateTime? ToDateTime(object? value) => value switch
    {
        DateTime dateTime => dateTime,
        DateOnly dateOnly => dateOnly.ToDateTime(TimeOnly.MinValue),
        DateTimeOffset dateTimeOffset => dateTimeOffset.DateTime,
        _ => null,
    };
}
