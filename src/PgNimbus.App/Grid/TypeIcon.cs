using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering;

namespace PgNimbus.App;

/// <summary>
/// The glyph of a results column's header or a schema tree row: a geometry scaled to
/// fit and centred in the control, in the inherited text colour. It draws what a
/// <see cref="PathIcon"/> does, as one element rather than five.
/// </summary>
/// <remarks>
/// For glyphs repeated per column or per row. Avalonia matches each new element against
/// every style of the app (docs/dev/design/ui-thread-audit.md), and the grid builds a
/// header for every column of the result, off screen too, so what a header is made of
/// is paid for hundreds of times on a wide result. Anywhere else use PathIcon, which
/// styles can reach.
/// </remarks>
public sealed class TypeIcon : Control, ICustomHitTest
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<TypeIcon, Geometry?>(nameof(Data));

    static TypeIcon()
    {
        AffectsRender<TypeIcon>(DataProperty, TextElement.ForegroundProperty);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    // The whole box answers the pointer, as PathIcon's transparent background does,
    // so its tooltip opens over the gaps in the glyph too.
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public override void Render(DrawingContext context)
    {
        if (Data is not { } geometry || GetValue(TextElement.ForegroundProperty) is not { } brush)
        {
            return;
        }

        var glyph = geometry.Bounds;
        if (glyph.Width <= 0 || glyph.Height <= 0)
        {
            return;
        }

        // On whole pixels, by the steps PathIcon's Viewbox (which clips) and Path take:
        // centred to a fraction of one, the glyph's straight edges blur.
        var pixels = LayoutHelper.GetLayoutScale(this);
        var box = LayoutHelper.RoundLayoutSizeUp(glyph.Size, pixels);
        var scale = Math.Min(Bounds.Width / box.Width, Bounds.Height / box.Height);
        var left = LayoutHelper.RoundLayoutValue((Bounds.Width - box.Width * scale) / 2, pixels);
        var top = LayoutHelper.RoundLayoutValue((Bounds.Height - box.Height * scale) / 2, pixels);
        using var clip = context.PushClip(new Rect(
            left,
            top,
            LayoutHelper.RoundLayoutValue(box.Width * scale, pixels),
            LayoutHelper.RoundLayoutValue(box.Height * scale, pixels)));
        scale *= Math.Min(box.Width / glyph.Width, box.Height / glyph.Height);
        using (context.PushTransform(
            Matrix.CreateTranslation(-glyph.X, -glyph.Y) * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(left, top)))
        {
            context.DrawGeometry(brush, null, geometry);
        }
    }
}
