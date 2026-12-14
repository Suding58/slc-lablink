using System;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Classroom.Client;
using Classroom.Desktop;

namespace Classroom.Teacher;

public partial class AccessPolicyEditor : UserControl
{
    private sealed record ModeChoice(AccessMode Mode, string Label, string Hint, string Icon);
    private sealed record EntryRow(string Value, string Title, string Detail, string Icon, bool Editable)
    {
        public bool HasDetail => Detail.Length != 0;
        public string RemoveLabel => "นำ " + Value + " ออกจากรายการ";
    }
    internal sealed record DeviceResult(string Device, string Caption, string Detail, string Icon,
        bool Confirmed = false, bool Attention = false);

    private bool web;
    private EntryRow[] rows = [];
    private DeviceResult[] previousResults = [];
    private string? openedResult;

    public AccessPolicyEditor()
    {
        InitializeComponent();
        PolicyColumns.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < 580;
            if (Grid.GetRow(RuleCatalog) == (stacked ? 1 : 0)) return;
            PolicyColumns.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "*,1.16*");
            Grid.SetColumn(RuleCatalog, stacked ? 0 : 1);
            Grid.SetRow(RuleCatalog, stacked ? 1 : 0);
        };
        Filter.TextChanged += (_, _) => FilterEntries();
        ModeList.SelectionChanged += (_, _) => ModeChanged?.Invoke();
        RuleSwitch.IsCheckedChanged += (_, _) => SwitchChanged?.Invoke();
        AddEntry.Click += (_, _) => RequestEntry?.Invoke(Entry.Text ?? "");
        Entry.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || !AddEntry.IsEnabled) return;
            args.Handled = true;
            RequestEntry?.Invoke(Entry.Text ?? "");
        };
    }

    internal event Action? ModeChanged;
    internal event Action? SwitchChanged;
    internal event Action<string>? RequestEntry;
    internal event Action<string>? RemoveEntry;

    internal void Configure(bool isWeb)
    {
        web = isWeb;
        DurationPanel.IsVisible = web;
        WebDuration.ItemsSource = new[] { "จนกว่าจะปิดกฎ", "1 นาที", "5 นาที", "15 นาที", "30 นาที", "60 นาที" };
        WebDuration.SelectedIndex = 0;
        var kind = web ? "เว็บไซต์" : "แอปพลิเคชัน";
        RuleTitle.Text = "กฎ" + kind;
        RuleGlyph.Glyph = web ? "global" : "widget-2";
        EntryGlyph.Glyph = web ? "global" : "folder-with-files";
        EntryLabel.Text = web ? "เพิ่มโดเมนหรือ URL" : "เพิ่มแอปจากรายการโปรแกรม";
        Entry.Watermark = web ? "เช่น classroom.google.com" : "ค้นหาชื่อแอป หรือชื่อไฟล์ .exe";
        Entry.MaxLength = web ? 350 : 100;
        EntryAction.Text = web ? "เพิ่มเว็บไซต์" : "เลือกแอป";
        AutomationProperties.SetName(Entry, EntryLabel.Text);
        AutomationProperties.SetName(RuleSwitch, "เปิดหรือปิดกฎ" + kind);
        AutomationProperties.SetName(ModeList, "รูปแบบการเข้าถึง" + kind);
        ModeList.ItemsSource = new ModeChoice[]
        {
            new(AccessMode.AllowOnly, "อนุญาตเฉพาะในรายการ", "เข้าได้เฉพาะรายการที่กำหนด", "list-check"),
            new(AccessMode.BlockListed, "บล็อกเฉพาะในรายการ", "รายการอื่นยังใช้งานได้", "shield-check"),
            new(AccessMode.BlockAll, "บล็อกทั้งหมด", "ระงับการเข้าถึงของหมวดนี้", "lock")
        };
    }

    internal int? DurationSeconds => WebDuration.SelectedIndex switch
    {
        1 => 60, 2 => 300, 3 => 900, 4 => 1800, 5 => 3600, _ => null
    };

    internal AccessMode? Mode
    {
        get => (ModeList.SelectedItem as ModeChoice)?.Mode;
        set => ModeList.SelectedItem = ModeList.Items.OfType<ModeChoice>().FirstOrDefault(choice => choice.Mode == value);
    }

    internal bool IsOn
    {
        get => RuleSwitch.IsChecked == true;
        set => RuleSwitch.IsChecked = value;
    }

    internal bool Editable => ModeList.IsEnabled;

    internal void SetState(bool ready, bool editable, string caption)
    {
        RuleSwitch.IsEnabled = ready;
        ModeList.IsEnabled = editable;
        Entry.IsEnabled = AddEntry.IsEnabled = editable;
        RuleCaption.Text = caption;
    }

    internal void ShowError(string? message)
    {
        if (!string.IsNullOrEmpty(message)) WindowFeedback.Show(this, message);
    }

    internal void ClearEntry()
    {
        Entry.Clear();
        Entry.Focus();
    }

    internal void ClearDraftInput()
    {
        Entry.Clear();
        Filter.Clear();
    }

    internal void ShowCatalog(string[] values, Func<string, string?> applicationLabel)
    {
        var mode = Mode;
        var hasList = mode is AccessMode.AllowOnly or AccessMode.BlockListed;
        var noun = web ? "เว็บไซต์" : "แอป";
        ListEditor.IsVisible = CountBadge.IsVisible = hasList;
        CatalogTitle.Text = mode switch
        {
            AccessMode.AllowOnly => noun + "ที่อนุญาต",
            AccessMode.BlockListed => noun + "ที่บล็อก",
            AccessMode.BlockAll => "บล็อก" + noun + "ทั้งหมด",
            _ => "รายการ" + noun
        };
        CatalogHint.Text = mode switch
        {
            AccessMode.BlockAll => "กฎนี้ครอบคลุมทั้งหมวด",
            null => "เลือกรูปแบบการเข้าถึงเพื่อจัดการรายการ",
            _ when Editable => "เพิ่มหรือนำรายการออกก่อนเปิดกฎ",
            _ => "ปิดสวิตช์เพื่อแก้ไขรายการ"
        };
        CatalogCount.Text = $"{values.Length} รายการ";
        if (values.Length <= 4 && !Filter.IsFocused && !string.IsNullOrWhiteSpace(Filter.Text)) Filter.Clear();
        Filter.IsVisible = values.Length > 4 || !string.IsNullOrWhiteSpace(Filter.Text);
        var next = values.Select(value =>
        {
            var title = web ? AccessSettings.WebsiteLink(value)?.IdnHost : applicationLabel(value);
            title ??= value;
            return new EntryRow(value, title, title == value ? "" : value, web ? "global" : "widget-2", Editable);
        }).ToArray();
        if (rows.SequenceEqual(next)) return;
        rows = next;
        FilterEntries();
    }

    private void FilterEntries()
    {
        var filter = Filter.Text?.Trim() ?? "";
        var shown = rows.Where(row => row.Title.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
            row.Value.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        Entries.ItemsSource = shown;
        EmptyEntries.IsVisible = shown.Length == 0;
        EmptyEntries.Text = rows.Length == 0 ? "ยังไม่มีรายการ" : "ไม่พบรายการที่ค้นหา";
    }

    private void OnRemoveEntry(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EntryRow { Editable: true } item }) RemoveEntry?.Invoke(item.Value);
    }

    internal void ShowResults(DeviceResult[] results, string? hint)
    {
        ResultsHint.Text = hint;
        ResultsHint.IsVisible = !string.IsNullOrEmpty(hint);
        if (previousResults.SequenceEqual(results)) return;
        previousResults = results;
        DeviceResults.ItemsSource = results;
        ShowResultDetail();
    }

    private void OnDeviceResult(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceResult result }) return;
        openedResult = openedResult == result.Device ? null : result.Device;
        ShowResultDetail();
    }

    private void ShowResultDetail()
    {
        var result = previousResults.FirstOrDefault(item => item.Device == openedResult);
        if (result is null) openedResult = null;
        ResultDetail.Text = result?.Detail;
        ResultDetail.IsVisible = result is not null;
    }
}
