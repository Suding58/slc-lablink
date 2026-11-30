using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Classroom.Client;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace Classroom.Desktop;

public sealed class DesktopTheme
{
    private const string Assets = "avares://Classroom.DesktopUi/Assets/";
    public static readonly FontFamily Niramit = new(Assets + "#Niramit");
    private static readonly Lazy<Bitmap> Mark = new(() =>
    {
        using var stream = AssetLoader.Open(new Uri(Assets + "SLC-LabLink-Title.png"));
        return new Bitmap(stream);
    });

    private static readonly Lazy<Dictionary<string, string[]>> IconPaths = new(() =>
    {
        using var stream = typeof(DesktopTheme).Assembly.GetManifestResourceStream("solar-paths.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)!;
    });
    private static readonly Lazy<Dictionary<string, Geometry[]>> Icons = new(() => IconPaths.Value
        .ToDictionary(entry => entry.Key, entry => entry.Value.Select(Geometry.Parse).ToArray()));

    public static IReadOnlyList<string> GetIconPaths(string name) => IconPaths.Value[name];

    public bool Dark { get; set; } = true;
    public string Canvas => Dark ? "#0C172A" : "#EEF2F8";
    public string Surface => Dark ? "#14233B" : "#FFFFFF";
    public string Soft => Dark ? "#192D49" : "#F3F6FC";
    public string Line => Dark ? "#2A3D5C" : "#DEE6F1";
    public string Ink => Dark ? "#EDF3FF" : "#122546";
    public string Muted => Dark ? "#A5B7D4" : "#526684";
    public string Accent => Dark ? "#A4BEFF" : "#294FD0";
    public string Success => Dark ? "#8AE3BC" : "#147958";
    public string Warn => Dark ? "#FFD897" : "#87550B";
    public string Error => Dark ? "#FFAEAA" : "#AB3644";
    public const string Navy = "#101E38";
    public const double InputHeight = 46;

    public void Apply(Window window)
    {
        window.FontFamily = Niramit;
        RenderOptions.SetTextRenderingMode(window, TextRenderingMode.Antialias);
        window.RequestedThemeVariant = Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        window.Background = Paint(Canvas);
    }

    public static WindowIcon WindowIcon()
    {
        using var stream = AssetLoader.Open(new Uri(Assets + "SLC-LabLink.ico"));
        return new WindowIcon(stream);
    }

    public static StyleInclude InputStyles() => new(new Uri(Assets)) { Source = new Uri("avares://Classroom.DesktopUi/GlassInputs.axaml") };

    public static Viewbox Brand(bool onDark = true)
    {
        var theme = new DesktopTheme { Dark = onDark };
        var wordmark = theme.Text("", 27, onDark ? "#F0F5FF" : "#122546", bold: true);
        wordmark.TextWrapping = TextWrapping.NoWrap;
        wordmark.Inlines!.Add(new Avalonia.Controls.Documents.Run("SLC "));
        wordmark.Inlines.Add(new Avalonia.Controls.Documents.Run("LabLink")
            { Foreground = Paint(onDark ? "#9DCFFF" : "#2E5CD3") });
        var subtitle = theme.Text(ProductIdentity.FullName, 13, onDark ? "#C3D5EE" : "#465D7A");
        subtitle.TextWrapping = TextWrapping.NoWrap;
        var mark = BrandMark();
        mark.Width = mark.Height = 39;
        var brand = new Viewbox
        {
            Child = Row(9, mark, Column(-3, wordmark, subtitle)), Width = 211, Height = 54,
            Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(brand, $"{ProductIdentity.Name} · {ProductIdentity.FullName}");
        return brand;
    }

    public static Image BrandMark() => new()
    {
        Source = Mark.Value, Width = 19, Height = 19, VerticalAlignment = VerticalAlignment.Center,
        Stretch = Stretch.Uniform
    };

    public static Border DeviceMark(bool online)
    {
        var mark = new Border { Child = new SolarGlyph { Glyph = online ? "monitor" : "monitor-off" } };
        mark.Classes.Add("station-mark");
        mark.Classes.Set("online", online);
        return mark;
    }

    public static IBrush Paint(string value) => new SolidColorBrush(Color.Parse(value));

    public TextBlock Text(string text, double size = 14, string? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, FontFamily = Niramit, Foreground = Paint(color ?? Ink),
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static StackPanel Column(double gap, params Control[] children)
    {
        var panel = new StackPanel { Spacing = gap };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    public static StackPanel Row(double gap, params Control[] children)
    {
        var panel = Column(gap, children);
        panel.Orientation = Orientation.Horizontal;
        panel.VerticalAlignment = VerticalAlignment.Center;
        return panel;
    }

    public static void Put(Grid grid, Control child, int column, int row = 0)
    {
        Grid.SetColumn(child, column);
        Grid.SetRow(child, row);
        grid.Children.Add(child);
    }

    public static Border Box(string fill, Control child, double radius = 0, Thickness padding = default, string? line = null) => new()
    {
        Child = child, Background = Paint(fill), CornerRadius = new CornerRadius(radius), Padding = padding,
        BorderBrush = line is null ? null : Paint(line), BorderThickness = new Thickness(line is null ? 0 : 1)
    };

    public static Control Icon(string name, string color, int size = 20) => Icon(name, Paint(color), size);

    internal static Control Icon(string name, IBrush color, int size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        var shapes = Icons.Value.TryGetValue(name, out var icon) ? icon : Icons.Value["info-circle"];
        foreach (var shape in shapes) canvas.Children.Add(new IconPath { Data = shape, Fill = color });
        return new Viewbox { Width = size, Height = size, Child = canvas, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center };
    }

    public Button Action(string name, string icon, bool primary = false) =>
        Action(name, Icon(icon, primary ? "#FFFFFF" : Accent, 18), primary);

    public Button Action(string name, Control icon, bool primary = false)
    {
        var label = Text(name, 14, primary ? "#FFFFFF" : Ink, bold: true);
        label.TextWrapping = TextWrapping.NoWrap;
        var button = new Button
        {
            Content = Row(7, icon, label),
            Background = primary ? Gradient("#3766DA", "#294BBC") : GlassSurface(),
            BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(13),
            Padding = new Thickness(13, 6), Height = 40,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("glass-action");
        AutomationProperties.SetName(button, name);
        return button;
    }

    public Button IconAction(string name, Control glyph, Action activate, double size = 36)
    {
        var button = new Button
        {
            Content = glyph, Width = size, Height = size, MinWidth = 0, MinHeight = 0,
            Background = GlassSurface(), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("glass-action");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => activate();
        return button;
    }

    public Button ThemeSwitch(Action activate) =>
        IconAction(Dark ? "โหมดสว่าง" : "โหมดมืด", Icon(Dark ? "sun" : "moon", Accent, 18), activate);

    public TextBox Input(string label, string? watermark = null, bool secret = false)
    {
        var input = new TextBox { Watermark = watermark, FontSize = 15, MinHeight = 44,
            PasswordChar = secret ? '●' : '\0' };
        AutomationProperties.SetName(input, label);
        return input;
    }

    public IBrush GlassSurface() => Dark ? Gradient("#D5344965", "#A0233450") : Gradient("#F7FFFFFF", "#DDE4F0FF");

    public Border GlassCard(Control content, double radius, Thickness padding)
    {
        var card = Box(Surface, content, radius, padding, Line);
        card.Background = GlassSurface();
        return card;
    }

    private static LinearGradientBrush Gradient(string near, string far) => new()
    {
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(Color.Parse(near), 0), new GradientStop(Color.Parse(far), 1)]
    };

    public Grid SignIn(Control form, bool student, string room, Control? windowActions = null, Action<Control>? onBrand = null,
        bool opaque = false, int radius = 27)
    {
        var scene = new Grid { Background = Brushes.Transparent };
        var logo = Brand(onDark: Dark);
        logo.Width = 178;
        logo.Height = 46;
        onBrand?.Invoke(logo);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Put(header, logo, 0);
        if (windowActions is not null) Put(header, windowActions, 1);
        var context = Text(room, 12, Muted);
        var contents = Column(16, header, form, context);
        if (opaque) contents.VerticalAlignment = VerticalAlignment.Center;
        var card = new Border
        {
            Name = "SignInCard", MaxWidth = opaque ? double.PositiveInfinity : 488,
            Margin = new Thickness(opaque ? 0 : 22), Padding = new Thickness(31, 26),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = opaque ? VerticalAlignment.Stretch : VerticalAlignment.Center,
            Child = contents, CornerRadius = new CornerRadius(radius),
            Background = opaque ? Paint(Surface) : Dark ? Gradient("#EF263B5A", "#F01C2D49") :
                Gradient("#F6FFFFFF", student ? "#E8EBFAF7" : "#E8EFF5FF"),
            BoxShadow = opaque ? default : BoxShadows.Parse(Dark ? "0 18 54 -10 #AB050F21" : "0 18 54 -10 #546287BD")
        };
        scene.Children.Add(card);
        return scene;
    }

    public void InputIcon(TextBox input, string name)
    {
        var glyph = Icon(name, Accent, 18);
        glyph.Margin = new Thickness(12, 0, 0, 0);
        input.InnerLeftContent = glyph;
    }
}

public sealed class SolarGlyph : ContentControl
{
    public static readonly StyledProperty<string?> GlyphProperty =
        AvaloniaProperty.Register<SolarGlyph, string?>(nameof(Glyph));

    public string? Glyph
    {
        get => GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == GlyphProperty || change.Property == ForegroundProperty) && Glyph is { } glyph)
            Content = DesktopTheme.Icon(glyph, Foreground ?? Brushes.Transparent, 18);
    }
}

public sealed class CompactStatusStrip : Border
{
    private const double StripHeight = 28;
    private readonly Grid layout = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 14 };
    private readonly StackPanel leading = DesktopTheme.Row(14);
    private readonly StackPanel trailing = DesktopTheme.Row(14);
    private DesktopTheme theme;
    private StatusItem[] current = [];

    public CompactStatusStrip(DesktopTheme theme)
    {
        this.theme = theme;
        Height = MinHeight = MaxHeight = StripHeight;
        Padding = new Thickness(20, 4);
        BorderThickness = new Thickness(0, 1, 0, 0);
        ClipToBounds = true;
        DesktopTheme.Put(layout, leading, 0);
        DesktopTheme.Put(layout, trailing, 1);
        leading.ClipToBounds = true;
        Child = layout;
        SizeChanged += (_, args) =>
        {
            if (current.Any(item => (args.PreviousSize.Width >= item.HideBelowWidth) !=
                (args.NewSize.Width >= item.HideBelowWidth))) Draw();
        };
        ApplyTheme(theme);
    }

    public void ApplyTheme(DesktopTheme value)
    {
        theme = value;
        Background = DesktopTheme.Paint(theme.Surface);
        BorderBrush = DesktopTheme.Paint(theme.Line);
        Draw();
    }

    public void Set(params StatusItem[] entries)
    {
        if (current.SequenceEqual(entries)) return;
        current = entries;
        Draw();
    }

    private void Draw()
    {
        leading.Children.Clear();
        trailing.Children.Clear();
        foreach (var item in current)
        {
            if (Bounds.Width < item.HideBelowWidth) continue;
            var color = item.Tone switch
            {
                StatusTone.Ready => theme.Success, StatusTone.Attention => theme.Warn,
                StatusTone.Error => theme.Error, StatusTone.Active => theme.Accent, _ => theme.Muted
            };
            var label = theme.Text(item.Text, 12, color);
            label.TextWrapping = TextWrapping.NoWrap;
            label.VerticalAlignment = VerticalAlignment.Center;
            Control marker = item.Tone == StatusTone.Live
                ? new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Fill = DesktopTheme.Paint("#EF4B62"),
                    VerticalAlignment = VerticalAlignment.Center }
                : DesktopTheme.Icon(item.Icon, color, 14);
            var entry = DesktopTheme.Row(6, marker, label);
            entry.VerticalAlignment = VerticalAlignment.Center;
            if (item.Detail is not null) ToolTip.SetTip(entry, item.Detail);
            (item.OnRight ? trailing : leading).Children.Add(entry);
        }
    }
}

public enum StatusTone { Neutral, Ready, Attention, Error, Active, Live }
public sealed record StatusItem(string Icon, string Text, StatusTone Tone = StatusTone.Neutral,
    bool OnRight = false, string? Detail = null, double HideBelowWidth = 0);
