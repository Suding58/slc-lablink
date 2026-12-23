using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    internal static readonly StringComparer OverviewNames = StringComparer.Create(CultureInfo.GetCultureInfo("th-TH"),
        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    private static readonly IComparer<IPAddress?> OverviewIps = Comparer<IPAddress?>.Create((left, right) =>
    {
        if (left is null) return right is null ? 0 : 1;
        if (right is null) return -1;
        var a = left.GetAddressBytes();
        var b = right.GetAddressBytes();
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : a.AsSpan().SequenceCompareTo(b);
    });

    private readonly Border overviewRailHeader = new();
    private readonly TextBlock overviewTotals = new();
    private readonly StackPanel overviewBadges = Row(7);
    private readonly CheckBox overviewImages = new() { Content = "แสดงภาพสด", IsChecked = true };
    private readonly Dictionary<string, string> overviewFrames = new(StringComparer.Ordinal);
    private readonly RadioButton[] overviewFilters = new RadioButton[3];
    private int overviewFilter;
    private string? overviewSelected;
    private bool updatingOverviewSelection;
    private bool OverviewStreaming => overviewImages.IsChecked == true && WindowState != WindowState.Minimized;

    private void InitializeOverview()
    {
        DeskList.Classes.Add("overview-stations");
        DeskList.ItemTemplate = new FuncDataTemplate<DeskRow>((item, _) => item is null ? null : OverviewRow(item));
        AutomationProperties.SetName(DeskList, "เครื่องผู้ใช้");
        AutomationProperties.SetName(DeskSearch, "ค้นหาเครื่องหรือผู้ใช้");
        AutomationProperties.SetName(DeskSort, "เรียงภาพสดและรายการเครื่อง");
        AutomationProperties.SetName(DeskGridSize, "ขนาดการ์ดภาพสด");
        DeskSort.ItemsSource = new[] { "ชื่อเครื่อง", "ที่อยู่ IP", "ออนไลน์ก่อน", "ออฟไลน์ก่อน" };
        DeskSort.SelectedIndex = 0;
        DeskList.DoubleTapped += (_, _) => OpenSelected();
        DeskList.SelectionChanged += (_, _) =>
        {
            if (!updatingOverviewSelection && DeskList.SelectedItem is DeskRow item) SelectOverviewDesk(item.Id);
        };
        DeskSearch.TextChanged += (_, _) => RefreshDeskList();
        DeskSort.SelectionChanged += (_, _) => RefreshDeskList();
        overviewImages.IsCheckedChanged += (_, _) =>
        {
            RefreshDeskList();
            UpdateOverviewStreaming();
        };
        ToolTip.SetTip(overviewImages, "เปิดหรือปิดภาพตัวอย่างในกริด");
        DeskGridSize.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty) SendOverviewOptions();
        };
    }

    private void UpdateOverviewStreaming()
    {
        if (api?.Token is null || closing) return;
        playerBridge?.SetFeeds(OverviewFeeds());
        _ = Refresh();
    }

    private void SendOverviewOptions() => playerBridge?.SetOverview(visibleDeskIds, (int)DeskGridSize.Value,
        visibleDeskIds.Contains(overviewSelected) ? overviewSelected : null);

    private void SelectOverviewDesk(string id)
    {
        if (overviewSelected == id && (DeskList.SelectedItem as DeskRow)?.Id == id) return;
        overviewSelected = id;
        if (DeskList.ItemsSource is DeskRow[] items)
            DeskList.SelectedItem = items.FirstOrDefault(item => item.Id == id);
        SendOverviewOptions();
    }

    private Feed[] OverviewFeeds() => desks.Select(desk =>
        (desk.Online && lastFeeds.GetValueOrDefault(desk.Id) is { } feed ? feed : new Feed(desk.Id, desk.Name, "", "")) with
        {
            Label = desk.Name, Focus = false, Control = false, Offline = !desk.Online, Address = desk.Address,
            IdentityLabel = desk.Online ? OverviewUser(desk) : null,
            LastSeenLabel = desk.LastSeen is { } seen ? $"เชื่อมต่อล่าสุด {seen.ToLocalTime():dd/MM HH:mm}" : null,
            CaptureError = desk.VideoError, Paused = !OverviewStreaming || desk.DesktopUnavailable,
            ImagesHidden = overviewImages.IsChecked != true, DesktopUnavailable = desk.DesktopUnavailable,
            SnapshotKey = $"{desk.PairingId:N}:{desk.Student}:{desk.Entry}"
        }).ToArray();

    private string OverviewState(Desk desk)
    {
        if (!desk.Online) return "offline";
        if (overviewImages.IsChecked != true) return "disabled";
        if (desk.DesktopUnavailable) return "protected";
        return overviewFrames.GetValueOrDefault(desk.Id) switch
        {
            "live" or "fallback" => "live",
            "cached" => "cached",
            "stale" => "stale",
            _ => "waiting"
        };
    }

    private static string OverviewStatusText(string state) => state switch
    {
        "live" => "ภาพสด",
        "waiting" => "รอภาพ",
        "cached" => "ภาพล่าสุด",
        "disabled" => "ปิดภาพสด",
        "protected" => "Windows ป้องกันจอ",
        "stale" => "ภาพค้าง",
        _ => "ออฟไลน์"
    };

    private void UpdateOverviewFrame(string id, string? state)
    {
        if (state is not ("live" or "fallback" or "waiting" or "stale" or "cached" or "disabled" or "offline" or "protected") ||
            !desks.Any(desk => desk.Id == id) || overviewFrames.GetValueOrDefault(id) == state) return;
        overviewFrames[id] = state;
        RefreshDeskList();
    }

    private static string OverviewUser(Desk desk) => desk.Student is not null ? $"ผู้ใช้ {desk.StudentLabel()}" :
        desk.Entry == EntryState.Guest ? "เข้าโดยไม่ระบุเลข" : "ยังไม่ระบุผู้ใช้";

    private void RefreshDeskList()
    {
        var term = DeskSearch.Text?.Trim() ?? "";
        var visible = SortOverview(desks.Where(desk => (overviewFilter switch { 1 => desk.Online, 2 => !desk.Online, _ => true }) &&
            (term.Length == 0 || (desk.Name + " " + desk.Id + " " + desk.StudentLabel() + " " + desk.Address)
                .Contains(term, StringComparison.OrdinalIgnoreCase)))).ToArray();
        var rows = visible.Select(desk => new DeskRow(desk.Id, desk.Name, OverviewDescription(desk),
            desk.Online, OverviewState(desk), desk.Online ? OverviewUser(desk) : desk.StationName ?? "ออฟไลน์")).ToArray();
        if (overviewSelected is not null && !desks.Any(desk => desk.Id == overviewSelected)) overviewSelected = null;
        if (DeskList.ItemsSource is not DeskRow[] current || !current.SequenceEqual(rows))
        {
            updatingOverviewSelection = true;
            try
            {
                DeskList.ItemsSource = rows;
                DeskList.SelectedItem = rows.FirstOrDefault(desk => desk.Id == overviewSelected);
            }
            finally { updatingOverviewSelection = false; }
        }
        deskListEmpty.IsVisible = rows.Length == 0;
        deskListEmpty.Text = desks.Length == 0 ? "ยังไม่มีเครื่องที่จับคู่" : "ไม่พบเครื่องที่ตรงกับตัวกรอง";
        visibleDeskIds = visible.Select(desk => desk.Id).ToArray();
        foreach (var id in overviewFrames.Keys.Where(id => !desks.Any(desk => desk.Id == id && desk.Online)).ToArray())
            overviewFrames.Remove(id);
        UpdateOverviewCounters();
        SendOverviewOptions();
    }

    private Control OverviewRow(DeskRow item)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6 };
        var identity = theme.Text(item.User, 12, theme.Muted);
        identity.TextWrapping = TextWrapping.NoWrap;
        identity.TextTrimming = TextTrimming.CharacterEllipsis;
        Put(row, DeviceMark(item.Online), 0);
        Put(row, Column(1, theme.Text(item.Name, 14, bold: true), identity), 1);
        Put(row, OverviewBadge(item.State, OverviewStatusText(item.State)), 2);
        ToolTip.SetTip(row, $"{item.Name} · {item.Description}");
        return row;
    }

    private Control OverviewBadge(string state, string text)
    {
        var dark = theme.Dark;
        var (background, ink, icon) = state switch
        {
            "live" => (dark ? "#4A2F45" : "#FFEDF1", dark ? "#FFADBA" : "#A52B43", ""),
            "waiting" or "cached" => (dark ? "#4D3A25" : "#FFF0DA", dark ? "#FFD29A" : "#8D510D", "clock-circle"),
            "protected" => (dark ? "#4D3A25" : "#FFF0DA", dark ? "#FFD29A" : "#8D510D", "lock"),
            "stale" => (dark ? "#54302D" : "#FFEEE9", dark ? "#FFBEB0" : "#983B29", "refresh"),
            _ => (dark ? "#293D58" : "#EAF0F6", dark ? "#BECDE3" : "#4B627D", "monitor-off")
        };
        var label = theme.Text(text, 12, ink, bold: true);
        Control mark = icon.Length > 0 ? Icon(icon, ink, 13) : new Ellipse { Width = 7, Height = 7, Fill = Paint("#EF4B62"),
            VerticalAlignment = VerticalAlignment.Center };
        var badge = Box(background, Row(4, mark, label), 11, new Thickness(6, 3));
        badge.VerticalAlignment = VerticalAlignment.Center;
        return badge;
    }

    private void UpdateOverviewCounters()
    {
        overviewTotals.Text = $"เครื่องที่จับคู่ {desks.Length} เครื่อง";
        var live = desks.Count(desk => OverviewState(desk) == "live");
        var cached = desks.Count(desk => OverviewState(desk) == "cached");
        var stale = desks.Count(desk => OverviewState(desk) == "stale");
        var online = desks.Count(desk => desk.Online);
        var offline = desks.Length - online;
        if (overviewFilters[0] is not null)
        {
            overviewFilters[0].Content = $"ทั้งหมด {desks.Length}";
            overviewFilters[1].Content = $"ออนไลน์ {online}";
            overviewFilters[2].Content = $"ออฟไลน์ {offline}";
        }
        var imagesEnabled = overviewImages.IsChecked == true;
        var protectedCount = desks.Count(desk => OverviewState(desk) == "protected");
        var waiting = online - live - stale - cached - protectedCount;
        var counts = new[] { live, waiting, cached, stale, offline, protectedCount, imagesEnabled ? 1 : 0 };
        if (overviewCounts.SequenceEqual(counts) && overviewBadges.Children.Count > 0) return;
        overviewCounts = counts;
        overviewBadges.Children.Clear();
        if (imagesEnabled)
        {
            overviewBadges.Children.Add(OverviewBadge("live", $"ภาพสด {live}"));
            overviewBadges.Children.Add(OverviewBadge("waiting", $"รอภาพ {waiting}"));
            if (cached + stale > 0) overviewBadges.Children.Add(OverviewBadge("cached", $"รออัปเดต {cached + stale}"));
            if (protectedCount > 0) overviewBadges.Children.Add(OverviewBadge("protected", $"พักภาพ {protectedCount}"));
        }
        else overviewBadges.Children.Add(OverviewBadge("disabled", "ปิดภาพสด"));
        overviewBadges.Children.Add(OverviewBadge("offline", $"ออฟไลน์ {offline}"));
    }

    private int[] overviewCounts = [];

    private IEnumerable<Desk> SortOverview(IEnumerable<Desk> items)
    {
        IOrderedEnumerable<Desk>? sorted = DeskSort.SelectedIndex switch
        {
            1 => items.OrderBy(desk => IPAddress.TryParse(desk.Address, out var address) ? address : null, OverviewIps),
            2 => items.OrderByDescending(desk => desk.Online),
            3 => items.OrderBy(desk => desk.Online),
            _ => null
        };
        string Name(Desk desk) => desk.StationName ?? desk.Name;
        return (sorted?.ThenBy(Name, OverviewNames) ?? items.OrderBy(Name, OverviewNames))
            .ThenBy(desk => desk.Id, StringComparer.Ordinal);
    }

    private string OverviewDescription(Desk desk)
    {
        var state = OverviewState(desk) switch
        {
            "live" => "ออนไลน์ · ภาพสด",
            "stale" => "ออนไลน์ · เคยได้รับภาพแต่ภาพหยุดอัปเดต",
            "cached" => "ออนไลน์ · กำลังแสดงภาพล่าสุดที่ได้รับ",
            "disabled" => "ออนไลน์ · ปิดภาพสดในกริด",
            "protected" => "ออนไลน์ · Windows พักภาพและการควบคุม ตรวจหน้าจอที่เครื่องผู้ใช้",
            "waiting" => desk.VideoError ?? "ออนไลน์ · ยังไม่ได้รับภาพ",
            _ => "ออฟไลน์"
        };
        return string.Join(" · ", new[]
        {
            state, desk.Address, desk.Version is { } version ? $"v{version.Display} · บิลด์ {version.Build}" : "ยังไม่มีข้อมูลเวอร์ชัน",
            desk.Student is null ? null : desk.StudentLabel(),
            desk.AppliedLocks == StationLocks.None ? null : LockCaption(desk.AppliedLocks),
            desk.Entry == EntryState.Waiting ? "รอใส่เลขประจำตัว" :
                desk.Entry == EntryState.Guest ? "เข้าโดยไม่ระบุรหัส" : null
        }.Where(value => !string.IsNullOrEmpty(value)));
    }

    private void BuildOverviewControls()
    {
        foreach (var control in new Control[] { DeskSort, DeskGridSize, overviewTotals, DeskSearch, overviewBadges, overviewImages })
            if (control.Parent is Panel panel) panel.Children.Remove(control);
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 9 };
        overviewTotals.Foreground = Paint(theme.Muted);
        overviewTotals.FontSize = 14;
        Put(heading, Column(2, theme.Text("ภาพสด", 30, bold: true), overviewTotals), 0);
        Put(heading, LiveActions(), 1);
        liveHeading!.Child = heading;
        deskPanel!.Background = Paint(theme.Surface);
        deskPanel.BorderBrush = Paint(theme.Line);
        DeskSearch.Height = 40;
        theme.InputIcon(DeskSearch, "magnifier");
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 2 };
        overviewRailHeader.Child = null;
        for (var i = 0; i < overviewFilters.Length; i++)
        {
            var index = i;
            var filter = new RadioButton { GroupName = "OverviewFilter", IsChecked = overviewFilter == i,
                FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 3) };
            filter.Classes.Add("viewer-mode");
            filter.IsCheckedChanged += (_, _) =>
            {
                if (filter.IsChecked != true) return;
                overviewFilter = index;
                RefreshDeskList();
            };
            overviewFilters[i] = filter;
            Put(filters, filter, i);
        }
        overviewRailHeader.Child = Column(8, Row(8, IconFor("devices"), theme.Text("เครื่องผู้ใช้", 17, bold: true)),
            DeskSearch, Box(theme.Soft, filters, 11, new Thickness(2), theme.Line), overviewImages);
        DeskSort.Height = 36;
        DeskSort.MinWidth = 112;
        DeskGridSize.Width = 92;
        var sort = Row(7, IconFor("sort-horizontal", 16), theme.Text("เรียงตาม", 13, theme.Muted), DeskSort);
        var size = Row(6, IconFor("widget-2", 16), theme.Text("ขนาดกริด", 13, theme.Muted), DeskGridSize);
        ToolTip.SetTip(DeskGridSize, "เลื่อนซ้ายให้การ์ดเล็กลง เลื่อนขวาให้การ์ดใหญ่ขึ้น");
        var controls = Row(11, sort, size);
        controls.HorizontalAlignment = HorizontalAlignment.Right;
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 10, RowSpacing = 4 };
        overviewBadges.VerticalAlignment = VerticalAlignment.Center;
        Put(toolbar, overviewBadges, 0);
        Put(toolbar, controls, 1);
        toolbar.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width < 520;
            Grid.SetColumn(controls, stacked ? 0 : 1);
            Grid.SetRow(controls, stacked ? 1 : 0);
        };
        overviewToolbar.Child = Box(theme.Surface, toolbar, 13, new Thickness(12, 7), theme.Line);
        overviewCounts = [];
        UpdateOverviewCounters();
    }
}
