using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private const string AssetRoot = "avares://Classroom.Setup/Assets/";
    private static readonly FontFamily Niramit = new($"{AssetRoot}#Niramit");
    private static readonly Dictionary<string, Geometry[]> Icons = LoadIcons();

    private string CanvasColor => dark ? "#0C172A" : "#EEF2F8";
    private string Surface => dark ? "#14233B" : "#FFFFFF";
    private string Soft => dark ? "#1B2D49" : "#F4F7FC";
    private string Line => dark ? "#2C4060" : "#DCE6F3";
    private string Ink => dark ? "#EDF3FF" : "#102446";
    private string Muted => dark ? "#B2C3DF" : "#4F6483";
    private string Accent => dark ? "#AFC7FF" : "#3158CB";
    private string Success => dark ? "#9AF5D8" : "#11725D";
    private string GreenFill => dark ? "#1D4848" : "#DDF6EE";
    private string ErrorColor => dark ? "#FFB1AE" : "#A03542";

    private static IBrush Paint(string color) => new SolidColorBrush(Color.Parse(color));

    private static TextBlock Label(string value, double size, string color, FontWeight weight = FontWeight.Normal, bool centered = false)
        => new() { Text = value, FontFamily = Niramit, FontSize = size, Foreground = Paint(color),
            FontWeight = weight, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0, Math.Ceiling(size * 0.15), 0, Math.Ceiling(size * 0.06)),
            TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left };

    private static StackPanel Column(double gap, params Control[] children)
    {
        var panel = new StackPanel { Spacing = gap };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static StackPanel Row(double gap, params Control[] children)
    {
        var panel = new StackPanel { Spacing = gap, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static void Put(Grid grid, Control child, int col, int row)
    {
        Grid.SetColumn(child, col);
        Grid.SetRow(child, row);
        grid.Children.Add(child);
    }

    private static Grid Split(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        Put(grid, left, 0, 0);
        Put(grid, right, 1, 0);
        right.VerticalAlignment = VerticalAlignment.Center;
        return grid;
    }

    private static Border Panel(string fill, Control content, int radius = 0, Thickness? padding = null, string? edge = null,
        Thickness? borderThickness = null)
        => new() { Background = Paint(fill), Child = content, CornerRadius = new CornerRadius(radius),
            Padding = padding ?? new Thickness(), BorderBrush = edge is null ? null : Paint(edge),
            BorderThickness = borderThickness ?? new Thickness(edge is null ? 0 : 1) };

    private static Border Tile(string fill, Control content, int radius, int size)
    {
        var tile = Panel(fill, content, radius);
        tile.Width = tile.Height = size;
        return tile;
    }

    private static Border Emblem(string icon, string color, string fill, int size, int glyph)
        => Tile(fill, SolarIcon(icon, color, glyph), size / 3, size);

    private static Dictionary<string, Geometry[]> LoadIcons()
    {
        using var resource = AssetLoader.Open(new Uri(AssetRoot + "solar-paths.json"));
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(resource)!
            .ToDictionary(entry => entry.Key, entry => entry.Value.Select(Geometry.Parse).ToArray());
    }

    private static Control SolarIcon(string name, string color, int size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var shape in Icons[name]) canvas.Children.Add(new IconPath { Data = shape, Fill = Paint(color) });
        return new Viewbox { Width = size, Height = size, Child = canvas, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center };
    }

    private Button MakeButton(string name, string icon, Action activate, bool primary = false)
    {
        var button = new Button
        {
            Content = Row(7, SolarIcon(icon, primary ? "#FFFFFF" : Accent, 17),
                Label(name, 14, primary ? "#FFFFFF" : Ink, FontWeight.Medium)),
            Background = Paint(primary ? "#315BD9" : Surface), BorderBrush = Paint(primary ? "#315BD9" : Line),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Height = 40,
            Padding = new Thickness(12, 0), VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        button.Click += (_, _) => activate();
        AutomationProperties.SetName(button, name);
        return button;
    }

    private Control Section(string title, Control content)
        => Panel(Surface, Column(13, Label(title, 21, Ink, FontWeight.SemiBold), content), 14, new Thickness(18, 15), Line);

    private Control Callout(string icon, string title, string description, Control? detail = null)
    {
        var glyph = Emblem(icon, Accent, dark ? "#283F76" : "#E0E9FF", 38, 23);
        glyph.HorizontalAlignment = HorizontalAlignment.Left;
        glyph.VerticalAlignment = VerticalAlignment.Top;
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 11 };
        var copy = Column(5, Label(title, 16, Ink, FontWeight.Medium), Label(description, 14, Muted));
        if (detail is not null) copy.Children.Add(detail);
        Put(layout, glyph, 0, 0);
        Put(layout, copy, 1, 0);
        return Panel(Soft, layout, 12, new Thickness(13), Line);
    }

    private Control Field(string text, string placeholder, string value, Action<string> changed)
        => Field(text, Input(text, placeholder, value, changed));

    private Control Field(string text, TextBox input) => Column(4, Label(text, 15, Ink, FontWeight.Medium), input);

    private TextBox Input(string text, string placeholder, string value, Action<string> changed)
    {
        var input = new TextBox { Text = value, Watermark = placeholder, FontFamily = Niramit, FontSize = 15,
            MinHeight = 43 };
        input.TextChanged += (_, _) => changed(input.Text ?? "");
        AutomationProperties.SetName(input, text);
        return input;
    }

    private Control SummaryRow(string field, string value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*"), MinHeight = 48 };
        Put(grid, Label(field, 15, Muted), 0, 0);
        Put(grid, Label(value, 15, Ink, FontWeight.Medium), 1, 0);
        return Panel(Surface, grid, edge: Line, borderThickness: new Thickness(0, 1, 0, 0));
    }

    private Border RoleEmblem() => IsTeacher
        ? Emblem(RoleIcon, Accent, dark ? "#2C4581" : "#E4ECFF", 43, 27)
        : Emblem(RoleIcon, Success, GreenFill, 43, 27);
}
