using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace PgNimbus.App.Views;

/// <summary>
/// A context menu built when it is first asked for, for the rows of a long list. A
/// <see cref="ContextMenu"/> written inside an item template is created with every row
/// the list realizes, and the schema tree's table menu is fourteen items with three
/// bindings each: a third of what expanding a schema cost the first time, for menus
/// nobody opened (docs/dev/design/ui-thread-audit.md).
/// </summary>
/// <remarks>
/// <c>RowMenu.Template</c> names a <see cref="DataTemplate"/> holding the menu. From the
/// first right-click on the menu is the row's ordinary <see cref="Control.ContextMenu"/>,
/// which also follows a recycled row to its next item.
/// </remarks>
public sealed class RowMenu
{
    public static readonly AttachedProperty<IDataTemplate?> TemplateProperty =
        AvaloniaProperty.RegisterAttached<RowMenu, Control, IDataTemplate?>("Template");

    static RowMenu()
    {
        Control.ContextRequestedEvent.AddClassHandler<Control>(static (row, e) =>
        {
            // Once the menu is set, Avalonia's own handler opens it.
            if (!e.Handled && row.ContextMenu is null && For(row) is { } menu)
            {
                menu.Open(row);
                e.Handled = true;
            }
        });
    }

    private RowMenu()
    {
    }

    public static IDataTemplate? GetTemplate(Control row) => row.GetValue(TemplateProperty);

    public static void SetTemplate(Control row, IDataTemplate? value) => row.SetValue(TemplateProperty, value);

    /// <summary>The row's context menu, built now if it has a template and nobody asked before; null for a row without one.</summary>
    public static ContextMenu? For(Control row)
    {
        if (row.ContextMenu is null && GetTemplate(row) is { } template)
        {
            row.ContextMenu = (ContextMenu?)template.Build(row.DataContext);
        }

        return row.ContextMenu;
    }
}
