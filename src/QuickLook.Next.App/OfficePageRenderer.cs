using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Windows.Foundation;
using Windows.UI.Text;
using Color = Windows.UI.Color;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace QuickLook.Next.App;

/// <summary>A picture on a page, with the size in page units it is drawn at before cropping.</summary>
internal sealed record OfficePicture(OfficeLayoutItem Item, double Width, double Height, Action<ImageSource> Show);

/// <summary>
/// Draws one slide or document page at its natural size (96 units per inch) from the parser's
/// structured layout. The caller scales the result and loads the pictures.
/// </summary>
internal sealed class OfficePageRenderer((bool Enabled, Color Background, Color Foreground) highContrast)
{
    private const int MaxElementsPerPage = 6_000;
    private const int MaxNesting = 12;
    private const int MaxTableColumns = 64;
    private const int MaxPathChars = 256 * 1024;
    // Lets text run past its box instead of being clipped by it, as Office does.
    private const double Overflow = 10_000;
    private const double DefaultFontSize = 12;
    private static readonly string LeaderDots = new('.', 400);
    private static readonly Dictionary<string, FontFamily> FontFamilies = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, SolidColorBrush> _brushes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SolidColorBrush _textBrush = new(highContrast.Enabled ? highContrast.Foreground : Colors.Black);
    private readonly List<OfficePicture> _pictures = [];
    private int _elements;

    /// <summary>Pictures of the created content, in drawing order.</summary>
    public IReadOnlyList<OfficePicture> Pictures => _pictures;

    /// <summary>Creates a page that is at least <paramref name="height"/> high and grows with its text.</summary>
    public FrameworkElement CreatePage(OfficeLayout layout, OfficePage page, double width, double height)
    {
        var root = new Grid
        {
            Width = width,
            MinHeight = height,
            Background = Gradient(page.BackgroundGradient, width, height)
                ?? DocumentBrush(page.BackgroundColor)
                ?? new SolidColorBrush(highContrast.Enabled ? highContrast.Background : Colors.White),
        };
        if (!highContrast.Enabled
            && page.Layer is int layer
            && layer >= 0
            && layer < (layout.Layers?.Length ?? 0))
        {
            root.Children.Add(CreateItems(layout.Layers![layer].Items, 0));
        }

        OfficeLayoutItem[] behind = page.Items.Where(static item => item.BehindText).ToArray();
        if (behind.Length > 0)
            root.Children.Add(CreateItems(behind, 0));

        double[] margins = Sides(page.Margins);
        double textWidth = Math.Max(16, width - margins[0] - margins[2]);
        double headerDistance = page.HeaderFooterDistance is { Length: 2 } distances ? Length(distances[0]) : 0;
        double footerDistance = page.HeaderFooterDistance is { Length: 2 } ? Length(page.HeaderFooterDistance[1]) : 0;
        AddFlow(root, page.Header, new Thickness(margins[0], headerDistance, margins[2], 0), VerticalAlignment.Top);
        AddFlow(root, page.Footer, new Thickness(margins[0], 0, margins[2], footerDistance), VerticalAlignment.Bottom);
        AddFlow(root, page.Blocks, new Thickness(margins[0], margins[1], margins[2], margins[3]), VerticalAlignment.Top);

        if (behind.Length < page.Items.Length)
            root.Children.Add(CreateItems(page.Items.Where(static item => !item.BehindText), 0));
        return root;

        void AddFlow(Grid parent, OfficeBlock[]? blocks, Thickness margin, VerticalAlignment alignment)
        {
            if (blocks is not { Length: > 0 })
                return;
            StackPanel flow = CreateFlow(blocks, textWidth, noWrap: false, 0);
            flow.Margin = margin;
            flow.VerticalAlignment = alignment;
            parent.Children.Add(flow);
        }
    }

    /// <summary>Creates positioned items on a canvas that never clips them.</summary>
    public Canvas CreateItems(IEnumerable<OfficeLayoutItem> items, int depth = 0)
    {
        var canvas = new Canvas();
        foreach (OfficeLayoutItem item in items.OrderBy(static item => item.ZIndex))
        {
            if (!Take())
                break;
            if (CreateItem(item, depth) is not { } element)
                continue;
            Canvas.SetLeft(element, Position(item.X));
            Canvas.SetTop(element, Position(item.Y));
            canvas.Children.Add(element);
        }
        return canvas;
    }

    private bool Take() => _elements++ < MaxElementsPerPage;

    private FrameworkElement? CreateItem(OfficeLayoutItem item, int depth)
    {
        double width = Length(item.Width);
        double height = Length(item.Height);
        FrameworkElement? picture = item.Kind.Equals("image", StringComparison.OrdinalIgnoreCase)
            ? CreatePicture(item, width, height)
            : null;
        FrameworkElement? outline = CreateOutline(item, width, height);
        FrameworkElement? text = CreateItemText(item, width, height, depth);
        if (item.FlipHorizontal || item.FlipVertical)
        {
            Mirror(picture, item);
            Mirror(outline, item);
        }
        // A frame lies on its picture, a fill shows through it.
        bool isFilled = item.FillColor is not null || item.Gradient is not null;
        FrameworkElement[] parts = new[] { isFilled ? outline : picture, isFilled ? picture : outline, text }
            .OfType<FrameworkElement>()
            .ToArray();
        if (parts.Length == 0)
            return null;

        FrameworkElement element = parts[0];
        if (parts.Length > 1)
        {
            var group = new Canvas { Width = width, Height = height };
            foreach (FrameworkElement part in parts)
                group.Children.Add(part);
            element = group;
        }
        if (item.Rotation != 0 && double.IsFinite(item.Rotation))
        {
            var rotated = element;
            // A mirrored part already owns its transform.
            if (element.RenderTransform is ScaleTransform)
            {
                rotated = new Canvas { Width = width, Height = height, Children = { element } };
            }
            rotated.RenderTransformOrigin = new Point(0.5, 0.5);
            rotated.RenderTransform = new RotateTransform { Angle = item.Rotation };
            return rotated;
        }
        return element;
    }

    private static void Mirror(FrameworkElement? element, OfficeLayoutItem item)
    {
        if (element is null)
            return;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = new ScaleTransform
        {
            ScaleX = item.FlipHorizontal ? -1 : 1,
            ScaleY = item.FlipVertical ? -1 : 1,
        };
    }

    // The outline and fill of an item, in an element of exactly the item's size.
    private FrameworkElement? CreateOutline(OfficeLayoutItem item, double width, double height)
    {
        Brush? fill = highContrast.Enabled
            ? null
            : Gradient(item.Gradient, width, height) ?? DocumentBrush(item.FillColor);
        Brush? stroke = string.IsNullOrEmpty(item.StrokeColor)
            ? null
            : highContrast.Enabled ? _textBrush : DocumentBrush(item.StrokeColor);
        if (fill is null && stroke is null)
            return null;

        double thickness = stroke is null ? 0 : item.StrokeWidth > 0 ? Math.Clamp(item.StrokeWidth, 0.75, 100) : 1;
        if (CreateShape(item, width, height, thickness) is not { } shape)
            return null;
        shape.Fill = shape is Line ? null : fill;
        if (stroke is not null)
        {
            shape.Stroke = stroke;
            shape.StrokeThickness = thickness;
            if (item.StrokeDash is "dash" or "dot")
            {
                shape.StrokeDashArray = item.StrokeDash == "dot"
                    ? new DoubleCollection { 1, 1.5 }
                    : new DoubleCollection { 4, 3 };
            }
        }
        return new Canvas { Width = width, Height = height, Children = { shape } };
    }

    private static Shape? CreateShape(OfficeLayoutItem item, double width, double height, double thickness)
    {
        Shape shape;
        switch (item.Shape?.ToLowerInvariant())
        {
            case "line":
                return new Line { X2 = width, Y2 = height };
            case "path":
                return ParsePath(item.Path) is { } geometry ? new Path { Data = geometry } : null;
            case "ellipse" or "oval":
                shape = new Ellipse();
                break;
            default:
                double radius = Math.Clamp(Finite(item.CornerRadius), 0, Math.Min(width, height) / 2);
                if (radius > 0)
                    radius += thickness / 2;
                shape = new Rectangle { RadiusX = radius, RadiusY = radius };
                break;
        }
        // Office centres an outline on the edge; XAML draws it inside.
        shape.Width = width + thickness;
        shape.Height = height + thickness;
        Canvas.SetLeft(shape, -thickness / 2);
        Canvas.SetTop(shape, -thickness / 2);
        return shape;
    }

    private static Geometry? ParsePath(string? data)
    {
        if (string.IsNullOrEmpty(data)
            || data.Length > MaxPathChars
            || data.AsSpan().ContainsAnyExcept("FMLCZ0123456789.,- "))
        {
            return null;
        }
        try
        {
            return XamlBindingHelper.ConvertValue(typeof(Geometry), data) as Geometry;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "Office outline skipped: " + ex.Message);
            return null;
        }
    }

    private FrameworkElement? CreatePicture(OfficeLayoutItem item, double width, double height)
    {
        if (width < 1 || height < 1)
            return null;

        double[] crop = item.Crop is { Length: 4 } sides && sides.All(double.IsFinite) ? sides : [0, 0, 0, 0];
        double visibleX = 1 - crop[0] - crop[2];
        double visibleY = 1 - crop[1] - crop[3];
        if (visibleX is < 0.01 or > 100 || visibleY is < 0.01 or > 100)
        {
            crop = [0, 0, 0, 0];
            visibleX = visibleY = 1;
        }
        double fullWidth = width / visibleX;
        double fullHeight = height / visibleY;
        double opacity = item.Opacity is { } value && double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        string name = string.IsNullOrWhiteSpace(item.ImageName)
            ? UiStrings.OfficeEmbeddedImageAccessibleName
            : item.ImageName;

        if (item.Shape is not null || item.CornerRadius > 0)
        {
            if (CreateShape(item, width, height, 0) is not { } shape || shape is Line)
                return null;
            shape.Opacity = opacity;
            AutomationProperties.SetName(shape, name);
            _pictures.Add(new(item, fullWidth, fullHeight, source => shape.Fill = new ImageBrush
            {
                ImageSource = source,
                Stretch = Stretch.Fill,
                RelativeTransform = new CompositeTransform
                {
                    ScaleX = 1 / visibleX,
                    ScaleY = 1 / visibleY,
                    TranslateX = -crop[0] / visibleX,
                    TranslateY = -crop[1] / visibleY,
                },
            }));
            return new Canvas { Width = width, Height = height, Children = { shape } };
        }

        var image = new Image { Width = fullWidth, Height = fullHeight, Stretch = Stretch.Fill, Opacity = opacity };
        AutomationProperties.SetName(image, name);
        _pictures.Add(new(item, fullWidth, fullHeight, source => image.Source = source));
        if (visibleX == 1 && visibleY == 1)
            return image;
        Canvas.SetLeft(image, -crop[0] * fullWidth);
        Canvas.SetTop(image, -crop[1] * fullHeight);
        return new Canvas
        {
            Width = width,
            Height = height,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) },
            Children = { image },
        };
    }

    private FrameworkElement? CreateItemText(OfficeLayoutItem item, double width, double height, int depth)
    {
        OfficeBlock[] blocks = item.Blocks ?? [];
        if (blocks.Length == 0 && !string.IsNullOrWhiteSpace(item.Text))
        {
            blocks = [new OfficeBlock
            {
                Paragraph = new OfficeParagraph
                {
                    Runs = [new OfficeRun(item.Text)
                    {
                        FontSize = item.FontSize ?? DefaultFontSize,
                        Bold = item.Bold,
                        Italic = item.Italic,
                    }],
                },
            }];
        }
        if (blocks.Length == 0 || depth >= MaxNesting)
            return null;

        bool sideways = item.TextDirection is "clockwise" or "counterclockwise";
        double boxWidth = sideways ? height : width;
        double boxHeight = sideways ? width : height;
        double[] inset = Sides(item.Inset);
        double textWidth = Math.Max(1, boxWidth - inset[0] - inset[2]);
        bool noWrap = item.NoWrap || item.TextDirection == "stacked";
        if (item.TextDirection == "stacked")
            blocks = Stack(blocks);
        StackPanel flow = CreateFlow(blocks, textWidth, noWrap, depth + 1);

        (flow.VerticalAlignment, double top, double bottom) = item.VerticalAlignment switch
        {
            "center" => (VerticalAlignment.Center, Overflow, Overflow),
            "bottom" => (VerticalAlignment.Bottom, Overflow, 0d),
            _ => (VerticalAlignment.Top, 0d, Overflow),
        };
        double left = 0;
        double right = 0;
        if (noWrap)
        {
            flow.MinWidth = textWidth;
            (flow.HorizontalAlignment, left, right) = blocks[0].Paragraph?.Alignment switch
            {
                "center" => (HorizontalAlignment.Center, Overflow, Overflow),
                "right" => (HorizontalAlignment.Right, Overflow, 0d),
                _ => (HorizontalAlignment.Left, 0d, Overflow),
            };
        }
        flow.Margin = new Thickness(inset[0] - left, inset[1] - top, inset[2] - right, inset[3] - bottom);

        var box = new Grid { Width = boxWidth, Height = boxHeight, Children = { flow } };
        double angle = item.TextDirection switch { "clockwise" => 90, "counterclockwise" => -90, _ => 0 };
        // Office turns the text of a vertically flipped shape upside down.
        if (item.FlipVertical)
            angle += 180;
        if (angle == 0)
            return box;
        box.RenderTransformOrigin = new Point(0.5, 0.5);
        box.RenderTransform = new RotateTransform { Angle = angle };
        if (!sideways)
            return box;
        Canvas.SetLeft(box, (width - boxWidth) / 2);
        Canvas.SetTop(box, (height - boxHeight) / 2);
        return new Canvas { Width = width, Height = height, Children = { box } };
    }

    // One character per line.
    private static OfficeBlock[] Stack(OfficeBlock[] blocks)
        => blocks.Select(static block => block.Paragraph is not { } paragraph
            ? block
            : new OfficeBlock
            {
                Paragraph = paragraph with
                {
                    Alignment = "center",
                    Runs = paragraph.Runs
                        .Select(static (run, index) => run with
                        {
                            Text = (index == 0 ? "" : "\n") + string.Join('\n', TextElements(run.Text)),
                        })
                        .ToArray(),
                },
            }).ToArray();

    private static IEnumerable<string> TextElements(string text)
    {
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
            yield return elements.GetTextElement();
    }

    private StackPanel CreateFlow(OfficeBlock[] blocks, double width, bool noWrap, int depth)
    {
        var flow = new StackPanel();
        if (depth >= MaxNesting)
            return flow;
        foreach (OfficeBlock block in blocks)
        {
            if (!Take())
                break;
            FrameworkElement? element = block switch
            {
                { Paragraph: { } paragraph } => CreateParagraph(paragraph, width, noWrap),
                { Table: { } table } => CreateTable(table, depth),
                { Columns: { } columns } => CreateColumns(columns, width, depth),
                { Drawing: { } drawing } => CreateDrawing(drawing, depth),
                _ => null,
            };
            if (element is not null)
                flow.Children.Add(element);
        }
        return flow;
    }

    private Grid CreateColumns(OfficeColumns columns, double width, int depth)
    {
        int count = Math.Clamp(columns.Columns.Length, 1, 12);
        double gap = Math.Clamp(Finite(columns.Gap), 0, width / count);
        double columnWidth = Math.Max(1, (width - gap * (count - 1)) / count);
        var grid = new Grid { ColumnSpacing = gap };
        foreach ((OfficeBlock[] blocks, int index) in columns.Columns.Take(count).Select((blocks, index) => (blocks, index)))
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(columnWidth) });
            StackPanel flow = CreateFlow(blocks, columnWidth, noWrap: false, depth + 1);
            Grid.SetColumn(flow, index);
            grid.Children.Add(flow);
        }
        return grid;
    }

    private Canvas CreateDrawing(OfficeDrawing drawing, int depth)
    {
        Canvas canvas = CreateItems(drawing.Items, depth + 1);
        canvas.Width = Length(drawing.Width);
        canvas.Height = Length(drawing.Height);
        Place(canvas, drawing.Alignment, Finite(drawing.Indent), Length(drawing.SpaceBefore), Length(drawing.SpaceAfter));
        if (canvas.Height == 0)
            Canvas.SetZIndex(canvas, drawing.Items.All(static item => item.BehindText) ? -1 : 1);
        return canvas;
    }

    // Wider content than the text column sticks out of it instead of being clipped.
    private static void Place(FrameworkElement element, string? alignment, double indent, double before, double after)
    {
        (element.HorizontalAlignment, double left, double right) = alignment switch
        {
            "center" => (HorizontalAlignment.Center, -Overflow, -Overflow),
            "right" => (HorizontalAlignment.Right, -Overflow, 0d),
            _ => (HorizontalAlignment.Left, indent, -Overflow),
        };
        element.Margin = new Thickness(left, before, right, after);
    }

    private FrameworkElement CreateTable(OfficeTable table, int depth)
    {
        var grid = new Grid();
        double[] widths = table.ColumnWidths.Take(MaxTableColumns).Select(Length).ToArray();
        foreach (double columnWidth in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(columnWidth) });
        foreach (OfficeTableRow row in table.Rows)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = Length(row.MinHeight) });

        var lines = new List<FrameworkElement>();
        var drawn = new HashSet<(bool Vertical, int Edge, int Start, int Length)>();
        for (int rowIndex = 0; rowIndex < table.Rows.Length; rowIndex++)
        {
            foreach (OfficeTableCell cell in table.Rows[rowIndex].Cells)
            {
                if (cell.Column < 0 || cell.Column >= widths.Length || !Take())
                    continue;
                int columnSpan = Math.Clamp(cell.ColumnSpan, 1, widths.Length - cell.Column);
                int rowSpan = Math.Clamp(cell.RowSpan, 1, table.Rows.Length - rowIndex);
                double[] padding = Sides(cell.Padding);
                double cellWidth = widths.AsSpan(cell.Column, columnSpan).ToArray().Sum();
                if (DocumentBrush(cell.FillColor) is { } fill && Take())
                {
                    // The overlap hides the seams scaling would leave between neighbouring cells.
                    AddCell(new Rectangle { Fill = fill, Margin = new Thickness(0, 0, -0.6, -0.6) });
                }
                StackPanel content = CreateFlow(
                    cell.Blocks, Math.Max(1, cellWidth - padding[0] - padding[2]), noWrap: false, depth + 1);
                content.Margin = new Thickness(padding[0], padding[1], padding[2], padding[3]);
                content.VerticalAlignment = cell.VerticalAlignment switch
                {
                    "center" => VerticalAlignment.Center,
                    "bottom" => VerticalAlignment.Bottom,
                    _ => VerticalAlignment.Top,
                };
                AddCell(content);
                AddLine(0, vertical: true, cell.Column, rowIndex, rowSpan);
                AddLine(1, vertical: false, rowIndex, cell.Column, columnSpan);
                AddLine(2, vertical: true, cell.Column + columnSpan, rowIndex, rowSpan);
                AddLine(3, vertical: false, rowIndex + rowSpan, cell.Column, columnSpan);

                void AddCell(FrameworkElement element)
                {
                    SetCell(element, rowIndex, cell.Column, rowSpan, columnSpan);
                    grid.Children.Add(element);
                }

                void AddLine(int side, bool vertical, int edge, int start, int length)
                {
                    if (cell.Borders is not { Length: 4 } borders
                        || borders[side] is not { } border
                        || LineBrush(border) is not { } brush
                        || !drawn.Add((vertical, edge, start, length))
                        || !Take())
                    {
                        return;
                    }
                    double thickness = LineWidth(border);
                    bool atStart = side < 2;
                    var line = new Rectangle { Fill = brush };
                    if (vertical)
                    {
                        line.Width = thickness;
                        line.HorizontalAlignment = atStart ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                        line.Margin = atStart
                            ? new Thickness(-thickness / 2, 0, 0, 0)
                            : new Thickness(0, 0, -thickness / 2, 0);
                    }
                    else
                    {
                        line.Height = thickness;
                        line.VerticalAlignment = atStart ? VerticalAlignment.Top : VerticalAlignment.Bottom;
                        line.Margin = atStart
                            ? new Thickness(0, -thickness / 2, 0, 0)
                            : new Thickness(0, 0, 0, -thickness / 2);
                    }
                    SetCell(line, rowIndex, cell.Column, rowSpan, columnSpan);
                    lines.Add(line);
                }
            }
        }
        foreach (FrameworkElement line in lines)
            grid.Children.Add(line);
        Place(grid, table.Alignment, Finite(table.Indent), 0, 0);
        return grid;
    }

    private static void SetCell(FrameworkElement element, int row, int column, int rowSpan, int columnSpan)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetRowSpan(element, rowSpan);
        Grid.SetColumnSpan(element, columnSpan);
    }

    private SolidColorBrush? LineBrush(OfficeBorder border)
        => highContrast.Enabled ? _textBrush : DocumentBrush(border.Color);

    private static double LineWidth(OfficeBorder border) => Math.Clamp(Finite(border.Width), 0.75, 24);

    private FrameworkElement CreateParagraph(OfficeParagraph paragraph, double width, bool noWrap)
    {
        double left = Finite(paragraph.Left);
        double right = Finite(paragraph.Right);
        double firstLine = Finite(paragraph.FirstLine);
        double available = Math.Max(1, width - left - right);
        FrameworkElement element;
        if (paragraph.CenterRuns is { Length: > 0 } || paragraph.EndRuns is { Length: > 0 })
        {
            element = CreateTabbedLine(paragraph, available, firstLine);
        }
        else if (paragraph.Bullet is { } bullet && paragraph.Alignment is not ("center" or "right"))
        {
            // The marker hangs in front of the text, or pushes it aside when it is wider.
            double hanging = Math.Max(0, -firstLine);
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = hanging });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(CreateText([bullet], paragraph, 0, noWrap: true, alignment: null));
            FrameworkElement text = CreateText(paragraph.Runs, paragraph, 0, noWrap, paragraph.Alignment);
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            left += firstLine;
            element = line;
        }
        else
        {
            OfficeRun[] runs = paragraph.Bullet is { } inline
                ? [inline with { Text = inline.Text + " " }, .. paragraph.Runs]
                : paragraph.Runs;
            element = CreateText(runs, paragraph, paragraph.Bullet is null ? firstLine : 0, noWrap, paragraph.Alignment);
        }

        double before = Length(paragraph.SpaceBefore);
        double after = Length(paragraph.SpaceAfter);
        OfficeBorder?[] borders = paragraph.Borders is { Length: 4 } sides ? sides : [null, null, null, null];
        SolidColorBrush? fill = DocumentBrush(paragraph.FillColor);
        OfficeBorder? border = borders.FirstOrDefault(static side => side is not null);
        if (fill is not null || border is not null)
        {
            // Lines sit outside the text's own indents.
            var thickness = new Thickness(Side(0), Side(1), Side(2), Side(3));
            var padding = new Thickness(
                thickness.Left > 0 ? 5 : 0, thickness.Top > 0 ? 1.5 : 0,
                thickness.Right > 0 ? 5 : 0, thickness.Bottom > 0 ? 1.5 : 0);
            left -= thickness.Left + padding.Left;
            right -= thickness.Right + padding.Right;
            element = new Border
            {
                Background = fill,
                BorderBrush = border is null ? null : LineBrush(border),
                BorderThickness = thickness,
                Padding = padding,
                Child = element,
            };
        }
        element.Margin = new Thickness(left, before, right, after);
        return element;

        double Side(int index) => borders[index] is { } side ? LineWidth(side) : 0;
    }

    // Text at the start, middle and end of one line, as tab stops place it.
    private FrameworkElement CreateTabbedLine(OfficeParagraph paragraph, double width, double firstLine)
    {
        var line = new Grid();
        bool leader = paragraph.Leader;
        line.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = leader ? GridLength.Auto : new GridLength(1, GridUnitType.Star),
        });
        if (leader)
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        OfficeRun[] start = paragraph.Bullet is { } bullet
            ? [bullet with { Text = bullet.Text + "\u2003" }, .. paragraph.Runs]
            : paragraph.Runs;
        if (start.Length > 0)
        {
            FrameworkElement text = CreateText(start, paragraph, Math.Max(0, firstLine), noWrap: false, alignment: null);
            text.MaxWidth = Math.Max(1, width * 0.92);
            text.HorizontalAlignment = HorizontalAlignment.Left;
            line.Children.Add(text);
        }
        if (paragraph.CenterRuns is { Length: > 0 } center)
        {
            FrameworkElement text = CreateText(center, paragraph, 0, noWrap: true, "center");
            text.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumnSpan(text, line.ColumnDefinitions.Count);
            line.Children.Add(text);
        }
        if (paragraph.EndRuns is { Length: > 0 } end)
        {
            FrameworkElement text = CreateText(end, paragraph, 0, noWrap: true, alignment: null);
            text.MaxWidth = width;
            text.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(text, line.ColumnDefinitions.Count - 1);
            line.Children.Add(text);
            if (leader)
            {
                FrameworkElement dots = CreateText(
                    [end[0] with { Text = LeaderDots, Underline = false }], paragraph, 0, noWrap: true, "right");
                dots.VerticalAlignment = VerticalAlignment.Bottom;
                dots.Margin = new Thickness(3, 0, 3, 0);
                AutomationProperties.SetAccessibilityView(dots, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                Grid.SetColumn(dots, 1);
                line.Children.Add(dots);
            }
        }
        return line;
    }

    private FrameworkElement CreateText(
        OfficeRun[] runs,
        OfficeParagraph paragraph,
        double firstLine,
        bool noWrap,
        string? alignment)
    {
        OfficeRun lead = runs.FirstOrDefault() ?? new OfficeRun("");
        TextWrapping wrapping = noWrap ? TextWrapping.NoWrap : TextWrapping.Wrap;
        TextAlignment textAlignment = alignment switch
        {
            "center" => TextAlignment.Center,
            "right" => TextAlignment.Right,
            "justify" or "distributed" => TextAlignment.Justify,
            _ => TextAlignment.Left,
        };
        double lineHeight = Math.Clamp(Finite(paragraph.LineHeight), 0, 2_000);
        LineStackingStrategy stacking = paragraph.LineHeightExact && lineHeight > 0
            ? LineStackingStrategy.BlockLineHeight
            : LineStackingStrategy.MaxHeight;

        if (firstLine < 0)
        {
            var hanging = new Paragraph { TextIndent = firstLine };
            AddRuns(hanging.Inlines, runs, lead);
            var rich = new RichTextBlock
            {
                TextWrapping = wrapping,
                TextAlignment = textAlignment,
                LineHeight = lineHeight,
                LineStackingStrategy = stacking,
                IsTextSelectionEnabled = false,
                IsTextScaleFactorEnabled = false,
                FontSize = FontSize(lead),
                Foreground = _textBrush,
            };
            if (Font(lead.Font) is { } richFont)
                rich.FontFamily = richFont;
            rich.Blocks.Add(hanging);
            foreach (TextHighlighter highlighter in Highlighters(runs, 0))
                rich.TextHighlighters.Add(highlighter);
            return rich;
        }

        var block = new TextBlock
        {
            TextWrapping = wrapping,
            TextAlignment = textAlignment,
            LineHeight = lineHeight,
            LineStackingStrategy = stacking,
            IsTextScaleFactorEnabled = false,
            FontSize = FontSize(lead),
            Foreground = _textBrush,
        };
        if (Font(lead.Font) is { } font)
            block.FontFamily = font;
        string indent = firstLine > 0 ? Spaces(firstLine, block.FontSize) : "";
        if (indent.Length > 0)
            block.Inlines.Add(new Run { Text = indent });
        AddRuns(block.Inlines, runs, lead);
        foreach (TextHighlighter highlighter in Highlighters(runs, indent.Length))
            block.TextHighlighters.Add(highlighter);
        return block;
    }

    private void AddRuns(InlineCollection inlines, OfficeRun[] runs, OfficeRun lead)
    {
        foreach (OfficeRun source in runs)
        {
            if (source.Text.Length == 0 || !Take())
                continue;
            var run = new Run { Text = source.Text };
            if (source.FontSize != lead.FontSize)
                run.FontSize = FontSize(source);
            if (source.Font != lead.Font && Font(source.Font) is { } font)
                run.FontFamily = font;
            if (source.Bold)
                run.FontWeight = FontWeights.Bold;
            if (source.Italic)
                run.FontStyle = FontStyle.Italic;
            if (source.Underline)
                run.TextDecorations |= TextDecorations.Underline;
            if (source.Strike)
                run.TextDecorations |= TextDecorations.Strikethrough;
            if (DocumentBrush(source.Color) is { } color)
                run.Foreground = color;
            inlines.Add(run);
        }
    }

    private IEnumerable<TextHighlighter> Highlighters(OfficeRun[] runs, int start)
    {
        foreach (OfficeRun run in runs)
        {
            if (run.Text.Length > 0 && DocumentBrush(run.Highlight) is { } brush)
            {
                yield return new TextHighlighter
                {
                    Background = brush,
                    Foreground = DocumentBrush(run.Color) ?? _textBrush,
                    Ranges = { new TextRange { StartIndex = start, Length = run.Text.Length } },
                };
            }
            start += run.Text.Length;
        }
    }

    private static string Spaces(double width, double fontSize)
    {
        width = Math.Min(width, 2_000);
        int ems = (int)(width / fontSize);
        int thin = (int)Math.Round((width - ems * fontSize) / (fontSize * 0.2));
        return new string('\u2003', ems) + new string('\u2009', thin);
    }

    private static double FontSize(OfficeRun run)
        => run.FontSize > 0 && double.IsFinite(run.FontSize) ? Math.Clamp(run.FontSize, 1, 1_000) : DefaultFontSize;

    // Only plain family names: XAML would load a font file from a path or URI.
    private static FontFamily? Font(string? names)
    {
        if (string.IsNullOrWhiteSpace(names))
            return null;
        if (FontFamilies.TryGetValue(names, out FontFamily? known))
            return known;
        if (names.Length > 200
            || names.Any(static ch => !char.IsLetterOrDigit(ch) && ch is not (' ' or ',' or '-' or '_' or '.' or '&' or '(' or ')')))
        {
            return null;
        }
        if (FontFamilies.Count >= 256)
            FontFamilies.Clear();
        return FontFamilies[names] = new FontFamily(names);
    }

    private SolidColorBrush? DocumentBrush(string? value)
    {
        if (highContrast.Enabled || string.IsNullOrEmpty(value))
            return null;
        if (_brushes.TryGetValue(value, out SolidColorBrush? known))
            return known;
        return OfficeColor.TryParse(value, out Color color) ? _brushes[value] = new SolidColorBrush(color) : null;
    }

    private Brush? Gradient(OfficeGradient? gradient, double width, double height)
    {
        if (highContrast.Enabled || gradient is null || width <= 0 || height <= 0)
            return null;
        var stops = new List<GradientStop>();
        foreach (OfficeGradientStop stop in gradient.Stops.Take(16))
        {
            if (OfficeColor.TryParse(stop.Color, out Color color))
                stops.Add(new GradientStop { Offset = Math.Clamp(Finite(stop.Offset), 0, 1), Color = color });
        }
        if (stops.Count < 2)
            return null;

        if (gradient.Angle is not { } angle || !double.IsFinite(angle))
        {
            // Reaches the corners, like Office's path gradients.
            var radial = new RadialGradientBrush { RadiusX = 0.71, RadiusY = 0.71 };
            stops.ForEach(radial.GradientStops.Add);
            return radial;
        }
        (double sin, double cos) = Math.SinCos(angle * Math.PI / 180);
        double reach = (Math.Abs(width * cos) + Math.Abs(height * sin)) / 2;
        var linear = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(width / 2 - cos * reach, height / 2 - sin * reach),
            EndPoint = new Point(width / 2 + cos * reach, height / 2 + sin * reach),
        };
        stops.ForEach(linear.GradientStops.Add);
        return linear;
    }

    private static double[] Sides(double[]? values)
        => values is { Length: 4 } ? values.Select(Length).ToArray() : [0, 0, 0, 0];

    private static double Finite(double value) => double.IsFinite(value) ? Math.Clamp(value, -20_000, 20_000) : 0;

    private static double Position(double value) => Finite(value);

    private static double Length(double value) => Math.Max(0, Finite(value));
}

internal static class OfficeColor
{
    /// <summary>Reads <c>#RRGGBB</c> or <c>#AARRGGBB</c>.</summary>
    public static bool TryParse(string? value, out Color color)
    {
        color = Colors.Transparent;
        ReadOnlySpan<char> hex = value.AsSpan().Trim().TrimStart('#');
        if (hex.Length is not (6 or 8)
            || !uint.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, null, out uint argb))
        {
            return false;
        }
        byte alpha = hex.Length == 8 ? (byte)(argb >> 24) : (byte)255;
        color = Color.FromArgb(alpha, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        return true;
    }
}
