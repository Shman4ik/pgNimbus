using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AvaloniaEdit.Highlighting;
using PgNimbus.App.Views;
using PgNimbus.Core.Commands;
using PgNimbus.Screenshot;

namespace PgNimbus.App.Tests;

/// <summary>
/// Row details and the cell inspector join the window the first time they open:
/// hidden, they cost each launch the styling of every element in them
/// (docs/dev/design/startup-2026-12.md). These hold that they stay out until then,
/// and that the first opening does what every later one does.
/// </summary>
public class OverlayHostingTests
{
    [Test]
    public async Task Neither_overlay_is_in_the_window_until_it_opens()
    {
        await Ui.Run(async () =>
        {
            var (window, vm) = Scenarios.Shell();
            Ui.Show(window);

            await Assert.That(Overlay(window, "RowDetailOverlay")).IsNull();
            await Assert.That(Overlay(window, "CellInspectorOverlay")).IsNull();

            vm.CellInspector.Open("note", "text");
            Ui.Settle();

            var inspector = Overlay(window, "CellInspectorOverlay")!;
            await Assert.That(inspector.Parent).IsSameReferenceAs(window.Content);
            await Assert.That(inspector.Bounds.Size).IsEqualTo(((Control)window.Content!).Bounds.Size);
            await Assert.That(Overlay(window, "RowDetailOverlay")).IsNull();

            // Closed, it stays where it is and is found again.
            Ui.Press(window, Key.Escape);
            await Assert.That(vm.CellInspector.IsOpen).IsFalse();
            vm.CellInspector.Open("note", "other");
            Ui.Settle();
            await Assert.That(Overlay(window, "CellInspectorOverlay")).IsSameReferenceAs(inspector);
            await Assert.That(InspectorUi.InspectorViewer(window).Text).IsEqualTo("other");
            window.Close();
        });
    }

    [Test]
    public async Task The_inspector_stacks_above_row_details_whichever_opened_first()
    {
        await Ui.Run(async () =>
        {
            var (window, vm) = Scenarios.Shell();
            Ui.Show(window);

            vm.CellInspector.Open("note", "text");
            Ui.Settle();
            vm.CellInspector.IsOpen = false;
            vm.IsRowDetailOpen = true;
            Ui.Settle();

            var children = ((Panel)window.Content!).Children;
            var details = children.IndexOf(Overlay(window, "RowDetailOverlay")!);
            await Assert.That(details).IsGreaterThan(-1);
            await Assert.That(children.IndexOf(Overlay(window, "CellInspectorOverlay")!)).IsEqualTo(details + 1);
            window.Close();
        });
    }

    [Test]
    public async Task An_overlay_already_open_when_the_window_is_shown_is_there()
    {
        await Ui.Run(async () =>
        {
            var (window, vm) = Scenarios.Shell();
            vm.CellInspector.Open("note", "text");
            vm.IsRowDetailOpen = true;
            Ui.Show(window);

            await Assert.That(Overlay(window, "CellInspectorOverlay")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(Overlay(window, "RowDetailOverlay")!.IsEffectivelyVisible).IsTrue();
            window.Close();
        });
    }

    [Test]
    public async Task The_first_opening_of_row_details_puts_focus_in_the_form()
    {
        await Ui.Run(async () =>
        {
            var (window, vm) = Scenarios.Shell();
            Ui.Show(window);
            InspectorUi.Seed(vm, """{"a": 1}""", editable: true);

            Ui.Press(window, CommandId.RowDetails);

            var panel = window.GetVisualDescendants().OfType<RowDetailPanel>().Single();
            await Assert.That(panel.IsKeyboardFocusWithin).IsTrue();

            Ui.Press(window, Key.Escape);
            await Assert.That(vm.IsRowDetailOpen).IsFalse();
            window.Close();
        });
    }

    [Test]
    public async Task A_theme_switch_before_the_first_opening_is_not_missed()
    {
        await Ui.Run(async () =>
        {
            // One highlighting definition per theme, so the reference says which is used.
            var light = ViewerHighlighting(ThemeVariant.Light, ThemeVariant.Light);
            var dark = ViewerHighlighting(ThemeVariant.Dark, ThemeVariant.Dark);

            await Assert.That(dark).IsNotSameReferenceAs(light);
            await Assert.That(ViewerHighlighting(ThemeVariant.Light, ThemeVariant.Dark)).IsSameReferenceAs(dark);
        });
    }

    private static IHighlightingDefinition? ViewerHighlighting(ThemeVariant shownIn, ThemeVariant switchedTo)
    {
        var (window, vm) = Scenarios.Shell();
        window.RequestedThemeVariant = shownIn;
        Ui.Show(window);
        window.RequestedThemeVariant = switchedTo;
        Ui.Settle();

        vm.CellInspector.Open("note", """{"a": 1}""");
        Ui.Settle();

        var highlighting = InspectorUi.InspectorViewer(window).SyntaxHighlighting;
        window.Close();
        return highlighting;
    }

    private static Border? Overlay(Window window, string name) =>
        window.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == name);
}
