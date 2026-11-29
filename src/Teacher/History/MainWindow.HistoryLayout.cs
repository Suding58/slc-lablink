using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private readonly Border historyContent = new();
    private readonly Border historyDetail = new() { IsVisible = false };
    private Grid? historyColumns;
    private RadioButton[] historyPresets = [];
    private int historyPreset = 2;
    private bool settingHistoryDates;
    private bool settingHistoryRows;
    private HistoryRow? currentHistoryDetail;

    private void InitializeHistory()
    {
        AutomationProperties.SetName(History, "รายการประวัติการใช้งาน");
        AutomationProperties.SetName(Since, "เริ่มวันที่");
        AutomationProperties.SetName(Until, "ถึงวันที่");
        AutomationProperties.SetName(FilterDevice, "รหัสเครื่อง");
        AutomationProperties.SetName(FilterStudent, "เลขประจำตัว");
        AutomationProperties.SetName(FilterType, "ประเภทเหตุการณ์");
        Since.SelectedDateFormat = Until.SelectedDateFormat = CalendarDatePickerFormat.Custom;
        Since.CustomDateFormatString = Until.CustomDateFormatString = "dd/MM/yyyy";
        Since.SelectedDateChanged += (_, _) => OnHistoryDatesEdited();
        Until.SelectedDateChanged += (_, _) => OnHistoryDatesEdited();
        History.RowHeight = 43;
        History.HeadersVisibility = DataGridHeadersVisibility.Column;
        History.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        History.SelectionMode = DataGridSelectionMode.Single;
        History.SelectionChanged += (_, _) =>
        {
            if (!settingHistoryRows && History.SelectedItem is HistoryRow row) ShowHistoryDetail(row);
        };
        foreach (var filter in new[] { FilterDevice, FilterStudent })
            filter.KeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter) return;
                ApplyHistoryFilters();
                args.Handled = true;
            };
    }

    private void OnHistoryDatesEdited()
    {
        if (settingHistoryDates || historyPreset == 2) return;
        var today = DateTime.Today;
        if (Until.SelectedDate?.Date == today &&
            Since.SelectedDate?.Date == today.AddDays(historyPreset == 0 ? 0 : -6)) return;
        ChooseHistoryPreset(2, apply: false);
    }

    private void ChooseHistoryPreset(int preset, bool apply = true)
    {
        historyPreset = preset;
        settingHistoryDates = true;
        try
        {
            if (historyPresets.Length == 3)
            {
                for (var i = 0; i < historyPresets.Length; i++)
                    historyPresets[i].IsChecked = i == preset;
            }
            if (preset < 2)
            {
                var today = DateTime.Today;
                Since.SelectedDate = today.AddDays(preset == 0 ? 0 : -6);
                Until.SelectedDate = today;
            }
        }
        finally { settingHistoryDates = false; }
        if (preset < 2 && apply) ApplyHistoryFilters();
    }

    private void BuildHistoryControls()
    {
        foreach (var child in new Control[] { FilterDevice, FilterStudent, FilterType, Since, Until, History, HistoryStatus, historyDetail })
            if (child.Parent is Panel panel) panel.Children.Remove(child);
        historyPresets = new[] { "วันนี้", "7 วันล่าสุด", "กำหนดช่วงเอง" }.Select((label, index) =>
        {
            var button = new RadioButton { Content = label, GroupName = "HistoryRange", IsChecked = index == historyPreset };
            button.Classes.Add("viewer-mode");
            button.IsCheckedChanged += (_, _) =>
            {
                if (!settingHistoryDates && button.IsChecked == true) ChooseHistoryPreset(index);
            };
            return button;
        }).ToArray();
        var presets = Row(3);
        foreach (var item in historyPresets) presets.Children.Add(item);
        theme.InputIcon(FilterDevice, "devices");
        theme.InputIcon(FilterStudent, "user-rounded");
        var filters = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,1.2*,*,*,Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 7, RowSpacing = 6
        };
        Control Field(string label, Control input) => Column(3, theme.Text(label, 12, theme.Muted, bold: true), input);
        var clear = Button("ล้าง", "close-circle", ClearHistoryFilters);
        var search = Button("ค้นหา", "magnifier", ApplyHistoryFilters, true);
        clear.Height = search.Height = InputHeight;
        clear.VerticalAlignment = search.VerticalAlignment = VerticalAlignment.Bottom;
        var fields = new[] { Field("เครื่อง", FilterDevice), Field("เลขประจำตัว", FilterStudent), Field("เหตุการณ์", FilterType),
            Field("เริ่มวันที่", Since), Field("ถึงวันที่", Until), clear, search };
        for (var i = 0; i < fields.Length; i++) Put(filters, fields[i], i);
        var wasCompact = false;
        filters.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Width < 850;
            if (compact == wasCompact) return;
            wasCompact = compact;
            filters.ColumnDefinitions = new ColumnDefinitions(compact ? "*,*,*,*" : "*,*,1.2*,*,*,Auto,Auto");
            for (var i = 0; i < fields.Length; i++)
            {
                Grid.SetRow(fields[i], compact && i >= 3 ? 1 : 0);
                Grid.SetColumn(fields[i], compact && i >= 3 ? i - 3 : i);
            }
        };
        var filterCard = Box(theme.Surface, Column(8, Row(8, IconFor("filter"), theme.Text("ตัวกรอง", 16, bold: true),
            Box(theme.Soft, presets, 10, new Thickness(3), theme.Line)), filters), 14, new Thickness(11, 8, 11, 11), theme.Line);

        HistoryStatus.Foreground = Paint(theme.Muted);
        HistoryStatus.FontSize = 13;
        var tableTitle = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8) };
        Put(tableTitle, Column(2, theme.Text("รายการล่าสุด", 16, bold: true), HistoryStatus), 0);
        Put(tableTitle, Row(5, IconFor("refresh", 14), theme.Text("อัปเดตอัตโนมัติ", 12, theme.Muted)), 1);
        var table = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Put(table, tableTitle, 0);
        Put(table, History, 0, 1);
        historyColumns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,0"), ColumnSpacing = 0 };
        Put(historyColumns, Box(theme.Surface, table, 14, line: theme.Line), 0);
        Put(historyColumns, historyDetail, 1);
        historyColumns.SizeChanged += (_, _) => ArrangeHistoryDetail();
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
        Put(body, filterCard, 0);
        Put(body, historyColumns, 0, 1);
        historyContent.Child = body;
        settingHistoryRows = true;
        try { BuildHistoryColumns(); } finally { settingHistoryRows = false; }
        RenderHistoryDetail();
    }

    private void BuildHistoryColumns()
    {
        History.Columns.Clear();
        History.Columns.Add(new DataGridTemplateColumn
        {
            Header = "วันและเวลา", Width = new DataGridLength(121), SortMemberPath = nameof(HistoryRow.Occurred),
            CellTemplate = new FuncDataTemplate<HistoryRow>((row, _) => row is null ? null :
                new Border { Padding = new Thickness(11, 0), VerticalAlignment = VerticalAlignment.Center,
                    Child = Column(0, theme.Text(row.Time, 13, bold: true), theme.Text(row.Date, 11, theme.Muted)) })
        });
        History.Columns.Add(new DataGridTextColumn
        { Header = "เครื่อง", Width = new DataGridLength(78), Binding = new Binding(nameof(HistoryRow.Device)) });
        History.Columns.Add(new DataGridTextColumn
        { Header = "เลขประจำตัว", Width = new DataGridLength(101), Binding = new Binding(nameof(HistoryRow.Student)) });
        History.Columns.Add(new DataGridTemplateColumn
        {
            Header = "เหตุการณ์", Width = new DataGridLength(142), SortMemberPath = nameof(HistoryRow.Kind),
            CellTemplate = new FuncDataTemplate<HistoryRow>((row, _) => row is null ? null : HistoryTag(row.Kind))
        });
        History.Columns.Add(new DataGridTextColumn
        {
            Header = "รายละเอียด", Binding = new Binding(nameof(HistoryRow.Value)), MinWidth = 90,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        History.Columns.Add(new DataGridTemplateColumn
        {
            Width = new DataGridLength(47), CanUserSort = false,
            CellTemplate = new FuncDataTemplate<HistoryRow>((row, _) => row is null ? null :
                theme.IconAction($"ดูรายละเอียด {row.Device} {row.Time}", IconFor("alt-arrow-right", 16),
                    () => ShowHistoryDetail(row), 28))
        });
    }

    private (string Title, string Icon, string Background, string Ink) HistoryKind(string kind)
    {
        var dark = theme.Dark;
        return kind switch
        {
            "web" => ("เข้าเว็บไซต์", "global", dark ? "#284369" : "#E6EEFF", theme.Accent),
            "app" => ("ใช้แอป", "widget-2", dark ? "#3A3058" : "#F1E9FF", dark ? "#DDC3FF" : "#7047A1"),
            "login" => ("เข้าสู่ระบบ", "login-2", dark ? "#21483E" : "#DFF3E9", theme.Success),
            "guest_login" => ("เข้าแบบไม่ระบุเลข", "user-rounded", dark ? "#21483E" : "#DFF3E9", theme.Success),
            "logout" => ("ออกจากระบบ", "logout-2", dark ? "#4C3823" : "#FFF1DB", theme.Warn),
            "error" => ("ข้อผิดพลาด", "info-circle", dark ? "#4D3041" : "#FFE8EC", theme.Error),
            _ => ("บันทึกโปรแกรม", "history", dark ? "#283C56" : "#EAF0F6", theme.Muted)
        };
    }

    private Control HistoryTag(string kind)
    {
        var (label, glyph, fill, ink) = HistoryKind(kind);
        var labelBlock = theme.Text(label, 11, ink, bold: true);
        labelBlock.TextWrapping = TextWrapping.NoWrap;
        var tag = Box(fill, Row(4, Icon(glyph, ink, 13), labelBlock), 10, new Thickness(6, 3));
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        tag.VerticalAlignment = VerticalAlignment.Center;
        return tag;
    }

    private void SetHistoryRows(HistoryRow[] rows)
    {
        if (History.ItemsSource is HistoryRow[] previous && previous.SequenceEqual(rows)) return;
        settingHistoryRows = true;
        try
        {
            History.ItemsSource = rows;
            if (currentHistoryDetail is { } item)
                History.SelectedItem = rows.FirstOrDefault(row => row.Id == item.Id && row.Device == item.Device);
        }
        finally { settingHistoryRows = false; }
    }

    private void ShowHistoryDetail(HistoryRow row)
    {
        if (currentHistoryDetail == row) return;
        currentHistoryDetail = row;
        if (History.SelectedItem is not HistoryRow selected || selected != row) History.SelectedItem = row;
        RenderHistoryDetail();
    }

    private void CloseHistoryDetail()
    {
        currentHistoryDetail = null;
        History.SelectedItem = null;
        RenderHistoryDetail();
    }

    private void RenderHistoryDetail()
    {
        historyDetail.IsVisible = currentHistoryDetail is not null;
        ArrangeHistoryDetail();
        if (currentHistoryDetail is not { } item) { historyDetail.Child = null; return; }
        var (eventName, _, _, _) = HistoryKind(item.Kind);
        var time = item.Occurred.ToLocalTime().ToString("d MMM yyyy · HH:mm:ss", ThaiUiCulture);
        var device = item.IsLocal ? item.Device : desks.FirstOrDefault(desk =>
            desk.Id.Equals(item.Device, StringComparison.OrdinalIgnoreCase))?.Name ?? item.Device;
        var source = item.IsLocal ? "บันทึกโปรแกรมเครื่องผู้ดูแล" :
            item.Kind is "runtime" or "error" ? "บันทึกโปรแกรมเครื่องผู้ใช้" : "ประวัติการใช้งานเครื่องผู้ใช้";
        var close = theme.IconAction("ปิดรายละเอียดเหตุการณ์", IconFor("close-circle", 17), CloseHistoryDetail, 32);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        Put(header, Row(7, IconFor("history"), theme.Text("รายละเอียดเหตุการณ์", 15, bold: true)), 0);
        Put(header, close, 1);
        var fields = new List<(string Label, string Value)>
        {
            ("เวลา", time), ("เครื่อง", device), ("เลขประจำตัว", item.Student), ("แหล่งข้อมูล", source)
        };
        if (item.Code is not null) fields.Add(("รหัสเหตุการณ์", item.Code));
        fields.Add(("การควบคุม", item.Control));
        var details = Column(8, HistoryTag(item.Kind),
            theme.Text(item.Code == "previous_run_interrupted" ? "โปรแกรมหยุดผิดปกติ" : eventName, 18, bold: true),
            theme.Text(item.Value, 14, theme.Muted));
        foreach (var field in fields)
        {
            details.Children.Add(new Border { Height = 1, Background = Paint(theme.Line) });
            details.Children.Add(Column(2, theme.Text(field.Label, 12, theme.Muted), theme.Text(field.Value, 13, bold: true)));
        }
        var copy = theme.Action("คัดลอกข้อมูล", "clipboard");
        copy.Click += async (_, _) =>
        {
            if (Clipboard is null) return;
            var text = string.Join(Environment.NewLine, new[] { $"{eventName} · {item.Value}" }
                .Concat(fields.Select(field => $"{field.Label} · {field.Value}")));
            try
            {
                await Clipboard.SetTextAsync(text);
                ShowFeedback("คัดลอกข้อมูลเหตุการณ์แล้ว", warning: false);
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { ShowFeedback("คัดลอกข้อมูลเหตุการณ์ไม่สำเร็จ"); }
        };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10 };
        Put(layout, header, 0);
        Put(layout, new ScrollViewer { Content = details }, 0, 1);
        Put(layout, copy, 0, 2);
        historyDetail.Child = Box(theme.Surface, layout, 14, new Thickness(11), theme.Line);
    }

    private void ArrangeHistoryDetail()
    {
        if (historyColumns is not { } layout) return;
        var show = currentHistoryDetail is not null;
        var split = show && layout.Bounds.Width >= 925;
        var width = split ? "315" : "0";
        var second = layout.ColumnDefinitions[1].Width.Value;
        if (second != (split ? 315 : 0)) layout.ColumnDefinitions = new ColumnDefinitions("*," + width);
        layout.ColumnSpacing = split ? 12 : 0;
        Grid.SetColumn(historyDetail, split ? 1 : 0);
        historyDetail.Width = show && !split ? 302 : double.NaN;
        historyDetail.HorizontalAlignment = split ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }
}
