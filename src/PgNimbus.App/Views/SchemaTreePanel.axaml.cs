using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PgNimbus.App.ViewModels;
using PgNimbus.Core.Localization;
using PgNimbus.Core.Query;
using PgNimbus.Core.Schema;

namespace PgNimbus.App.Views;

/// <summary>
/// The "Schemas" sidebar tab: the catalog TreeView with its per-node context
/// menus, plus drag-a-node-into-the-editor and double-tap-to-browse. Binds to a
/// <see cref="SchemaTreeViewModel"/> supplied as its DataContext by the host
/// window. Purely visual interaction lives here (drag arming, dialog owner
/// resolution); the actual window-level actions (open tab, refresh caches,
/// build the Alter Table VM) are the sub-ViewModel's host-supplied callbacks,
/// so this panel never reaches back into MainWindow (UI design rule 7).
/// </summary>
public partial class SchemaTreePanel : UserControl
{
    public SchemaTreePanel()
    {
        InitializeComponent();

        // TreeViewItem's own DoubleTapped handling (toggling expand) marks the
        // event Handled, so it never reaches a plain `+=` subscription on the
        // parent TreeView. Use AddHandler with handledEventsToo to still see it.
        SchemaTreeView.AddHandler(InputElement.DoubleTappedEvent, OnSchemaTreeDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);

        // Drag a schema/table/column out of the tree and drop it into the SQL
        // editor as a properly quoted identifier. The drag arms on press and
        // only starts after a small movement threshold, so plain clicks,
        // expander toggles, and double-click previews all behave as before.
        SchemaTreeView.AddHandler(InputElement.PointerPressedEvent, OnSchemaTreePointerPressed, RoutingStrategies.Tunnel);
        SchemaTreeView.AddHandler(InputElement.PointerMovedEvent, OnSchemaTreePointerMoved, RoutingStrategies.Tunnel);
        SchemaTreeView.AddHandler(InputElement.PointerReleasedEvent, (_, _) => _treeDragCandidate = null, RoutingStrategies.Tunnel);

        SchemaTreeView.ContextRequested += OnSchemaTreeContextRequested;
    }

    // Each node template carries its own menu, but a template root answers the
    // pointer only over its text and icons: a right-click on the rest of the row
    // (past the name, the indent, the padding) and the keyboard's menu key, which
    // asks on the row itself, opened nothing. Whatever the template did not take
    // arrives here and opens the same menu for the row it came from.
    private void OnSchemaTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled
            || (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true) is not { HeaderPresenter: { } header }
            || header.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => RowMenu.For(c) is not null) is not { ContextMenu: { } menu } root)
        {
            return;
        }

        // The menu key has no pointer to open at, so the menu goes under the row.
        var placement = menu.Placement;
        if (!e.TryGetPosition(root, out _))
        {
            menu.Placement = PlacementMode.Bottom;
        }

        menu.Open(root);
        menu.Placement = placement;
        e.Handled = true;
    }

    private SchemaTreeViewModel? Model => DataContext as SchemaTreeViewModel;

    // --- Schema-tree drag & drop into the editor --------------------------

    // Armed on press over a draggable node; the drag itself starts only after
    // the pointer moves past a threshold with the button still down. The press
    // args are kept because DoDragDropAsync can only start from them.
    private (Point Origin, string Text, PointerPressedEventArgs PressArgs)? _treeDragCandidate;
    private const double DragThreshold = 4;

    /// <summary>The SQL identifier a tree node drops as, quoted only where a bare name wouldn't round-trip.</summary>
    private static string? DragTextFor(object? node) => node switch
    {
        ColumnNode column => SqlIdentifier.QuoteIfNeeded(column.Name),
        TableNode table => $"{SqlIdentifier.QuoteIfNeeded(table.Schema)}.{SqlIdentifier.QuoteIfNeeded(table.Name)}",
        SchemaNode schema => SqlIdentifier.QuoteIfNeeded(schema.Name),
        _ => null,
    };

    private void OnSchemaTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SchemaTreeView).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var node = (e.Source as Visual)?.DataContext;
        _treeDragCandidate = DragTextFor(node) is { } text
            ? (e.GetPosition(SchemaTreeView), text, e)
            : null;
    }

    private async void OnSchemaTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_treeDragCandidate is not { } candidate)
        {
            return;
        }

        if (!e.GetCurrentPoint(SchemaTreeView).Properties.IsLeftButtonPressed)
        {
            _treeDragCandidate = null;
            return;
        }

        var position = e.GetPosition(SchemaTreeView);
        if (Math.Abs(position.X - candidate.Origin.X) < DragThreshold &&
            Math.Abs(position.Y - candidate.Origin.Y) < DragThreshold)
        {
            return;
        }

        _treeDragCandidate = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(candidate.Text));
        await DragDrop.DoDragDropAsync(candidate.PressArgs, data, DragDropEffects.Copy);
    }

    // --- Context-menu actions ---------------------------------------------

    // "Browse Rows" - the double-click's default action, offered by name.
    private void OnBrowseTableClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: TableNode table } && Model?.PreviewTableRequested is { } preview)
        {
            _ = preview(table);
        }
    }

    // "Copy Name" - the bare relation name, like the schema and role menus copy theirs.
    private async void OnCopyTableNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: TableNode table } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(table.Name);
        }
        catch (Exception)
        {
            // Another app holding the clipboard locked is not worth a crash.
        }
    }

    private void OnAlterTableClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: TableNode table } || Model?.AlterTableViewModelFactory is not { } factory)
        {
            return;
        }

        var alterTableViewModel = factory(table);
        // Same TableNode instance the schema tree displays, so reloading its
        // children in place picks up the ALTER TABLE without a full tree refresh.
        alterTableViewModel.SchemaChanged += () => _ = table.RefreshAsync();

        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            var dialog = new AlterTableDialog { DataContext = alterTableViewModel };
            dialog.ShowDialog(owner);
        }
    }

    // "Source (DDL)" - reconstructs the object's CREATE definition and opens it
    // in a new query tab.
    private async void OnShowSourceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: TableNode table } && Model?.ShowTableSourceRequested is { } showSource)
        {
            await showSource(table);
        }
    }

    private async void OnShowFunctionSourceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: FunctionNode function } && Model?.ShowFunctionSourceRequested is { } showSource)
        {
            await showSource(function);
        }
    }

    private void OnShowDefinitionSourceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ISourceDefinitionNode node } && Model?.ShowDefinitionSourceRequested is { } showSource)
        {
            showSource(node);
        }
    }

    // --- Schema actions ----------------------------------------------------

    private async void OnNewTableClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: SchemaNode schema } && Model?.NewTableRequested is { } newTable)
        {
            await newTable(schema);
        }
    }

    private void OnBackUpSchemaClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: SchemaNode schema })
        {
            Model?.BackUpSchemaRequested?.Invoke(schema);
        }
    }

    private void OnBackUpTableClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: TableNode table })
        {
            Model?.BackUpTableRequested?.Invoke(table);
        }
    }

    // The relation's Maintenance submenu. The host (MainViewModel) does the
    // confirm, the naming prompt and the refresh, so the palette's rows of the
    // same commands behave exactly like these.
    private void OnAnalyzeTableClick(object? sender, RoutedEventArgs e) => RequestMaintenance(sender, TableMaintenanceAction.Analyze);

    private void OnVacuumTableClick(object? sender, RoutedEventArgs e) => RequestMaintenance(sender, TableMaintenanceAction.Vacuum);

    private void OnTruncateTableClick(object? sender, RoutedEventArgs e) => RequestMaintenance(sender, TableMaintenanceAction.Truncate);

    private void OnRenameTableClick(object? sender, RoutedEventArgs e) => RequestMaintenance(sender, TableMaintenanceAction.Rename);

    private void OnDropTableClick(object? sender, RoutedEventArgs e) => RequestMaintenance(sender, TableMaintenanceAction.Drop);

    private async void RequestMaintenance(object? sender, TableMaintenanceAction action)
    {
        if (sender is MenuItem { Tag: TableNode table } && Model?.MaintenanceRequested is { } maintain)
        {
            await maintain(table, action);
        }
    }

    private async void OnCopySchemaNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: SchemaNode schema } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(schema.Name);
        }
        catch (Exception)
        {
            // Clipboard access can throw if another app holds it locked; a
            // failed copy is not worth surfacing, let alone crashing over.
        }
    }

    private async void OnManageRolesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SchemaTreeViewModel { ManageRolesRequested: { } manage })
        {
            await manage(null);
        }
    }

    private async void OnManageRoleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RoleNode role }
            && DataContext is SchemaTreeViewModel { ManageRolesRequested: { } manage })
        {
            await manage(role.Name);
        }
    }

    private async void OnCopyRoleNameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: RoleNode role } || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(role.Name);
        }
        catch (Exception)
        {
            // Another app holding the clipboard locked is not worth a crash.
        }
    }

    /// <summary>Reloads one group node's children, leaving the rest of the tree alone.</summary>
    private async void OnRefreshNodeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: SchemaTreeNode node })
        {
            await node.RefreshAsync();
        }
    }

    private async void OnRefreshSchemaClick(object? sender, RoutedEventArgs e)
    {
        // Just this schema's own children — the sidebar's refresh button is
        // still the way to reload the whole catalog (and the caches with it).
        if (sender is MenuItem { Tag: SchemaNode schema })
        {
            await schema.RefreshAsync();
        }
    }

    private async void OnToggleSchemaExcludedClick(object? sender, RoutedEventArgs e)
    {
        // Read the target state off the node, not the menu item's IsChecked:
        // the item's checked state is a OneWay projection of the node, and the
        // click has already flipped it locally by the time this runs.
        if (sender is MenuItem { Tag: SchemaNode schema } && Model?.SetSchemaExcludedFromCompletionRequested is { } setExcluded)
        {
            await setExcluded(schema, !schema.ExcludedFromCompletion);
        }
    }

    private void OnDropSchemaClick(object? sender, RoutedEventArgs e) => DropSchema(sender, cascade: false);

    private void OnDropSchemaCascadeClick(object? sender, RoutedEventArgs e) => DropSchema(sender, cascade: true);

    private async void DropSchema(object? sender, bool cascade)
    {
        if (sender is not MenuItem { Tag: SchemaNode schema } || Model?.DropSchemaRequested is not { } dropSchema)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        // CASCADE takes every table (and their data) in the schema with it, so
        // it says so; the plain drop is a RESTRICT that simply fails on a
        // non-empty schema, and the confirm says that too.
        var message = cascade
            ? Strings.Sidebar_DropSchemaCascadeConfirm(schema.Name)
            : Strings.Sidebar_DropSchemaConfirm(schema.Name);

        var confirm = new ConfirmDialog(message, Strings.Sidebar_DropButton);
        if (await confirm.ShowDialog<bool>(owner))
        {
            await dropSchema(schema, cascade);
        }
    }

    // --- Extension actions -------------------------------------------------

    // CREATE EXTENSION runs against the live database with no undo, same as
    // the drop just below — confirmed for the same reason (security audit
    // 2026-09, finding 6), naming the extension and the database it lands in.
    private async void OnInstallExtensionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExtensionNode extension } || Model?.SetExtensionInstalledRequested is not { } setInstalled)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var database = Model.DatabaseName;
        var message = string.IsNullOrEmpty(database)
            ? Strings.Sidebar_InstallExtensionConfirmNoDb(extension.Name)
            : Strings.Sidebar_InstallExtensionConfirm(extension.Name, database);

        var confirm = new ConfirmDialog(message, Strings.Sidebar_InstallButton);
        if (await confirm.ShowDialog<bool>(owner))
        {
            await setInstalled(extension, true);
        }
    }

    private async void OnDropExtensionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExtensionNode extension } || Model?.SetExtensionInstalledRequested is not { } setInstalled)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var confirm = new ConfirmDialog(Strings.Sidebar_DropExtensionConfirm(extension.Name), Strings.Sidebar_DropButton);
        if (await confirm.ShowDialog<bool>(owner))
        {
            await setInstalled(extension, false);
        }
    }

    private void OnSchemaTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Read the node off the tapped TreeViewItem's DataContext rather than
        // SchemaTreeView.SelectedItem: on the very first click of a row that
        // wasn't already selected, SelectedItem can still be stale/null at
        // the point this handler runs.
        var container = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        if (Model is null)
        {
            return;
        }

        var acted = false;
        switch (container?.DataContext)
        {
            case TableNode table when Model.PreviewTableRequested is { } preview:
                _ = preview(table);
                acted = true;
                break;
            // A function's natural default action is its source - same as the
            // context menu's "Source (DDL)".
            case FunctionNode { HasSource: true } function when Model.ShowFunctionSourceRequested is { } showSource:
                _ = showSource(function);
                acted = true;
                break;
            // Indexes and triggers: their source, in a new tab, like a function.
            case ISourceDefinitionNode node when Model.ShowDefinitionSourceRequested is { } showDefinition:
                showDefinition(node);
                acted = true;
                break;
        }

        // The double-click was the default action, not a request to expand. The
        // TreeViewItem has already toggled itself by the time this bubbles here (it
        // marks the event handled when it does), so put it back: browsing a table
        // used to leave its column list open in the tree as well. The chevron still
        // expands.
        if (acted && e.Handled && container is not null)
        {
            container.SetCurrentValue(TreeViewItem.IsExpandedProperty, !container.IsExpanded);
        }
    }
}
