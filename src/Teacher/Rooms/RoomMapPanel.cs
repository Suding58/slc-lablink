using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

internal sealed class RoomMapPanel : UserControl
{
    internal sealed record Draft(RoomMap? Working, string[] Selected, string? Issue, int Tool);
    private sealed record Move(RoomSeat? Seat, bool Administrator);
    private enum MapTool { Move, Aisle, Administrator, Door }
    private const int TileWidth = 118;
    private const int TileHeight = 76;
    private readonly DesktopTheme theme;
    private readonly Action<string> feedback;
    private readonly Action<string[]> manage;
    private readonly Func<RoomMap, Task<RoomMap>> save;
    private readonly Func<RoomSeatIssue, Task<RoomMap>> saveIssue;
    private readonly Func<bool> isActive;
    private readonly Grid board = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly Grid room = new() { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
        ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };
    private static readonly string[] RoomSides = ["ด้านบน", "ด้านขวา", "ด้านล่าง", "ด้านซ้าย"];
    private readonly Dictionary<RoomCell, Border> cells = [];
    private readonly TextBlock selection;
    private readonly TextBox issue;
    private readonly NumericUpDown rows = new() { Minimum = 1, Maximum = RoomMapSettings.MaxRows, Width = 94, FormatString = "0" };
    private readonly NumericUpDown columns = new() { Minimum = 1, Maximum = RoomMapSettings.MaxColumns, Width = 94, FormatString = "0" };
    private readonly ComboBox front = new() { ItemsSource = RoomSides, MinWidth = 112 };
    private readonly ComboBox grouping = new()
        { ItemsSource = new[] { "แนวนอน · ตามแถว", "แนวตั้ง · ตามคอลัมน์", "ทั้งแถวและคอลัมน์" }, MinWidth = 143 };
    private readonly ComboBox adminSide = new() { ItemsSource = RoomSides, MinWidth = 112 };
    private readonly ComboBox adminAlignment = new()
        { ItemsSource = new[] { "ต้นด้าน", "กึ่งกลาง", "ท้ายด้าน" }, MinWidth = 108 };
    private readonly ComboBox tool = new()
    {
        ItemsSource = new[] { "ย้ายเครื่อง", "วางหรือลบทางเดิน", "วางเครื่องผู้ดูแล", "วางหรือลบประตู" },
        MinWidth = 155, SelectedIndex = 0
    };
    private readonly Control viewBar, editor, issueBar, adminDockControls;
    private readonly Button editButton, placeAdmin, placeAisle, placeDoor, removeAdmin, unplace;
    private readonly WrapPanel tray = new() { ItemSpacing = 7, LineSpacing = 5 };
    private readonly Control unplacedPanel;
    private readonly HashSet<string> selected;
    private Dictionary<string, Desk> devices = new(StringComparer.Ordinal);
    private RoomMap? persisted, working;
    private Move? moving;
    private bool synchronizing, dragging, saving;
    private bool Editing => working is not null;
    private RoomMap? Current => working ?? persisted;

    public RoomMapPanel(DesktopTheme theme, Draft? draft, Action<string> feedback, Action<string[]> manage,
        Func<RoomMap, Task<RoomMap>> save, Func<RoomSeatIssue, Task<RoomMap>> saveIssue, Func<bool> isActive)
    {
        this.theme = theme;
        this.feedback = feedback;
        this.manage = manage;
        this.save = save;
        this.saveIssue = saveIssue;
        this.isActive = isActive;
        working = draft?.Working;
        selected = new(draft?.Selected ?? [], StringComparer.Ordinal);
        tool.SelectedIndex = draft?.Tool ?? 0;
        selection = theme.Text("", 13, theme.Muted);
        issue = theme.Input("หมายเหตุเครื่อง", "เช่น เมาส์เสีย หรือรอซ่อม");
        issue.MaxLength = 120;
        issue.Text = draft?.Issue;
        AutomationProperties.SetName(rows, "จำนวนแถว");
        AutomationProperties.SetName(columns, "จำนวนคอลัมน์");
        AutomationProperties.SetName(front, "ด้านหน้าห้อง");
        AutomationProperties.SetName(grouping, "แนวการเลือกกลุ่ม");
        AutomationProperties.SetName(adminSide, "ด้านที่วางเครื่องผู้ดูแลแยกจากโต๊ะผู้ใช้");
        AutomationProperties.SetName(adminAlignment, "ตำแหน่งเครื่องผู้ดูแลบนด้านที่เลือก");
        AutomationProperties.SetName(tool, "เครื่องมือแก้ไขผัง");

        editButton = Button("แก้ไขแผนผัง", "settings-minimalistic", () => BeginEdit(), true);
        placeAdmin = Button("วางเครื่องผู้ดูแล", "monitor", () => BeginEdit(MapTool.Administrator));
        placeAisle = Button("วางทางเดิน", "sort-horizontal", () => BeginEdit(MapTool.Aisle));
        placeDoor = Button("วางประตู", "login-2", () => BeginEdit(MapTool.Door));
        viewBar = Flow(
            Button("เลือกเครื่องพร้อมใช้ทั้งหมด", "list-check", () => Choose(Current?.Seats.Where(seat => seat.Issue is null) ?? [])),
            Button("จัดการเครื่องที่เลือก", "devices", () =>
            {
                if (selected.Count == 0) { feedback("เลือกเครื่องบนแผนผังก่อน"); return; }
                manage(selected.ToArray());
            }), selection, editButton, placeAisle, placeDoor, placeAdmin);
        removeAdmin = Button("นำเครื่องผู้ดูแลออก", "close-circle", () =>
        {
            if (working is not { } map) return;
            working = map with { Settings = map.Settings with { Administrator = null, AdministratorDock = null } };
            moving = null;
            Render();
        });
        unplace = Button("พักเครื่องที่เลือก", "close-circle", () =>
        {
            if (working is not { } map || moving?.Seat is not { } seat) return;
            working = map with { Seats = map.Seats.Select(old => old.Device == seat.Device ? old.At(null) : old).ToArray() };
            moving = null;
            Render();
        });
        var saveButton = Button("บันทึกแผนผัง", "check-circle", async () => await Commit(), true);
        var cancel = Button("ยกเลิกการแก้ไข", "close-circle", () =>
        {
            working = null;
            moving = null;
            feedback("");
            Render();
        });
        adminDockControls = Flow(Field("ด้านที่วางเครื่องผู้ดูแล", adminSide), Field("ตำแหน่งบนด้านนี้", adminAlignment));
        editor = Column(7, Flow(Field("แถว", rows), Field("คอลัมน์", columns), Field("ด้านหน้าห้อง", front),
                Field("เลือกกลุ่มตามแนว", grouping), Field("เครื่องมือ", tool)),
            Flow(saveButton, cancel, unplace, Button("วางเครื่องผู้ดูแล", "monitor", () => SelectTool(MapTool.Administrator)),
                Button("วางแยกนอกตาราง", "monitor", DockAdministrator), removeAdmin), adminDockControls,
            theme.Text("เลือกเครื่องมือแล้วคลิกบนผัง คลิกทางเดินหรือประตูซ้ำเพื่อลบ และวางประตูที่ขอบห้อง", 13, theme.Muted));
        issueBar = Column(6, issue, Flow(
            Button("ทำเครื่องหมายรอซ่อม", "info-circle", async () => await SetIssue(false)),
            Button("นำป้ายออก", "check-circle", async () => await SetIssue(true))));
        var fittedTray = Fit(tray);
        fittedTray.MaxHeight = 106;
        fittedTray.HorizontalAlignment = HorizontalAlignment.Left;
        unplacedPanel = Column(3, theme.Text("เครื่องที่ยังไม่ได้จัดวาง", 13, theme.Muted), fittedTray);
        unplacedPanel.IsVisible = false;
        var frame = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 8 };
        Put(frame, Column(6, viewBar, editor), 0);
        Put(frame, Fit(room), 0, 1);
        Put(frame, unplacedPanel, 0, 2);
        Put(frame, issueBar, 0, 3);
        Content = frame;

        rows.ValueChanged += (_, _) => ChangeSize();
        columns.ValueChanged += (_, _) => ChangeSize();
        front.SelectionChanged += (_, _) => ChangeDirection();
        grouping.SelectionChanged += (_, _) => ChangeDirection();
        adminSide.SelectionChanged += (_, _) => ChangeAdministratorDock();
        adminAlignment.SelectionChanged += (_, _) => ChangeAdministratorDock();
        tool.SelectionChanged += (_, _) => { moving = null; RefreshEditorButtons(); };
        Render();
    }

    public Draft Snapshot() => new(working, selected.ToArray(), issue.Text, tool.SelectedIndex);

    public string[] CollectionTargets() => Current?.Seats.Where(seat => seat.Issue is null &&
        (selected.Count == 0 || selected.Contains(seat.Device))).Select(seat => seat.Device).ToArray() ?? [];

    public void Apply(RoomMap map, Desk[] desks)
    {
        if (dragging || saving) return;
        var next = desks.ToDictionary(desk => desk.Id, StringComparer.Ordinal);
        var changed = persisted?.Revision != map.Revision || persisted?.Seats.SequenceEqual(map.Seats) != true ||
            !devices.Values.Select(DisplayKey).SequenceEqual(next.Values.Select(DisplayKey));
        devices = next;
        persisted = map;
        if (!changed) return;
        selected.RemoveWhere(id => !next.ContainsKey(id));
        Render();

        static object DisplayKey(Desk desk) => (desk.Id, desk.Name, desk.Online, desk.Entry, desk.LockExpires, desk.WebExpires);
    }

    private void BeginEdit(MapTool mode = MapTool.Move)
    {
        if (persisted is null) return;
        working = persisted;
        moving = null;
        SelectTool(mode);
        Render();
    }

    private void SelectTool(MapTool mode)
    {
        tool.SelectedIndex = (int)mode;
        feedback(mode switch
        {
            MapTool.Administrator => "คลิกโต๊ะว่างเพื่อวางหรือย้ายเครื่องผู้ดูแล แล้วกดบันทึกแผนผัง",
            MapTool.Aisle => "คลิกช่องว่างเพื่อวางทางเดิน คลิกซ้ำเพื่อลบ",
            MapTool.Door => "คลิกช่องว่างที่ขอบห้องเพื่อวางประตู คลิกซ้ำเพื่อลบ",
            _ => ""
        });
    }

    private async Task Commit()
    {
        if (working is not { } map || saving) return;
        saving = true;
        editor.IsEnabled = false;
        try
        {
            var result = await save(map);
            persisted = result;
            working = null;
            moving = null;
            feedback("บันทึกแผนผังแล้ว");
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.Conflict)
        { feedback("แผนผังหรือการจับคู่เปลี่ยนระหว่างแก้ไข กรุณายกเลิกแล้วเปิดโหมดแก้ไขอีกครั้ง"); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        { feedback("บันทึกแผนผังไม่ได้ ตรวจการเชื่อมต่อแล้วลองอีกครั้ง"); }
        finally
        {
            saving = false;
            editor.IsEnabled = true;
            Render();
        }
    }

    private async Task SetIssue(bool clear)
    {
        if (Current is not { } map || selected.Count != 1 || map.Seats.FirstOrDefault(seat => selected.Contains(seat.Device)) is not { } seat)
        { feedback("เลือกเครื่องเดียวก่อน"); return; }
        saving = true;
        issueBar.IsEnabled = false;
        var text = (issue.Text ?? "").Trim();
        var note = clear ? null : text.Length == 0 ? "รอซ่อม" : text;
        try
        {
            persisted = await saveIssue(new(seat.Device, seat.Pairing, note));
            issue.Text = note;
            feedback(clear ? "นำป้ายรอซ่อมออกแล้ว" : "ทำเครื่องหมายเครื่องไว้แล้ว");
            Render();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException)
        { feedback("เปลี่ยนสถานะเครื่องไม่ได้ กรุณาตรวจการเชื่อมต่อหรือการจับคู่"); }
        finally { saving = false; issueBar.IsEnabled = true; }
    }

    private void ChangeSize()
    {
        if (synchronizing || working is not { } map || rows.Value is not { } r || columns.Value is not { } c) return;
        var size = map.Settings with
        {
            Rows = Math.Clamp((int)r, 1, RoomMapSettings.MaxRows),
            Columns = Math.Clamp((int)c, 1, RoomMapSettings.MaxColumns)
        };
        var kept = map.Seats.Select(seat => seat.Cell is { } cell && !size.Contains(cell) ? seat.At(null) : seat).ToArray();
        int removed = kept.Count(seat => seat.Cell is null) - map.Seats.Count(seat => seat.Cell is null);
        bool removeAdministrator = size.Administrator is { } administrator && !size.Contains(administrator);
        var aisles = size.Aisles.Where(size.Contains).ToArray();
        int removedAisles = size.Aisles.Length - aisles.Length;
        var doors = size.DoorCells.Where(size.IsBoundary).ToArray();
        int removedDoors = size.DoorCells.Length - doors.Length;
        working = map with { Seats = kept, Settings = size with
        {
            Aisles = aisles,
            Doors = doors,
            Administrator = removeAdministrator ? null : size.Administrator
        } };
        moving = null;
        if (removed > 0 || removeAdministrator || removedAisles > 0 || removedDoors > 0)
            feedback(string.Join(" · ", new[] { removed > 0 ? $"พักเครื่องนอกผัง {removed} เครื่อง" : null,
                removedAisles > 0 ? $"นำทางเดินนอกผังออก {removedAisles} จุด" : null,
                removedDoors > 0 ? $"นำประตูที่ไม่อยู่ขอบผังใหม่ออก {removedDoors} จุด" : null,
                removeAdministrator ? "ตำแหน่งผู้ดูแลอยู่นอกผัง เลือกวางใหม่ได้" : null }.OfType<string>()));
        Render();
    }

    private void ChangeDirection()
    {
        if (synchronizing || working is not { } map || front.SelectedIndex < 0 || grouping.SelectedIndex < 0) return;
        working = map with { Settings = map.Settings with
            { Front = (RoomFront)front.SelectedIndex, Grouping = (RoomGrouping)grouping.SelectedIndex } };
        Render();
    }

    private void DockAdministrator()
    {
        if (working is not { } map) return;
        working = map with { Settings = map.Settings with
        {
            Administrator = null,
            AdministratorDock = map.Settings.AdministratorDock ?? new RoomAdministratorDock(map.Settings.Front)
        } };
        tool.SelectedIndex = 0;
        moving = null;
        feedback("เลือกด้านและตำแหน่งเครื่องผู้ดูแล แล้วกดบันทึกแผนผัง");
        Render();
    }

    private void ChangeAdministratorDock()
    {
        if (synchronizing || working is not { } map || map.Settings.AdministratorDock is null ||
            adminSide.SelectedIndex < 0 || adminAlignment.SelectedIndex < 0) return;
        working = map with { Settings = map.Settings with
        {
            AdministratorDock = new RoomAdministratorDock((RoomFront)adminSide.SelectedIndex,
                (RoomDockAlignment)adminAlignment.SelectedIndex)
        } };
        Render();
    }

    private void Choose(IEnumerable<RoomSeat> seats)
    {
        selected.Clear();
        selected.UnionWith(seats.Select(seat => seat.Device));
        issue.Text = selected.Count == 1 ? Current?.Seats.FirstOrDefault(seat => selected.Contains(seat.Device))?.Issue : "";
        Render();
    }

    private void Render()
    {
        viewBar.IsVisible = issueBar.IsVisible = !Editing;
        editor.IsVisible = Editing;
        editButton.IsEnabled = placeAdmin.IsEnabled = placeAisle.IsEnabled = placeDoor.IsEnabled = persisted is not null;
        selection.Text = $"เลือก {selected.Count} เครื่อง";
        RefreshEditorButtons();
        if (Current is not { } map) return;
        var settings = map.Settings;
        if (Editing)
        {
            synchronizing = true;
            rows.Value = settings.Rows;
            columns.Value = settings.Columns;
            front.SelectedIndex = (int)settings.Front;
            grouping.SelectedIndex = (int)settings.Grouping;
            if (settings.AdministratorDock is { } dock)
            {
                adminSide.SelectedIndex = (int)dock.Side;
                adminAlignment.SelectedIndex = (int)dock.Alignment;
            }
            synchronizing = false;
        }

        bool rowGroups = !Editing && settings.Grouping != RoomGrouping.Vertical;
        bool columnGroups = !Editing && settings.Grouping != RoomGrouping.Horizontal;
        board.Children.Clear();
        room.Children.Clear();
        cells.Clear();
        tray.Width = Math.Clamp((TileWidth + board.ColumnSpacing) * settings.Columns, 600, 1000);
        board.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("Auto", settings.Columns)
            .Prepend(rowGroups ? "Auto" : "0")));
        board.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", settings.Rows)
            .Prepend(columnGroups ? "Auto" : "0")));
        var seats = map.Seats.Where(seat => seat.Cell is not null).ToDictionary(seat => seat.Cell!);
        var aisles = settings.Aisles.ToHashSet();
        var doors = settings.DoorCells.ToHashSet();

        if (columnGroups)
            for (int column = 0; column < settings.Columns; column++)
            {
                int index = column;
                Put(board, Button($"แนวตั้ง {column + 1}", "list-check", () =>
                    Choose(map.Seats.Where(seat => seat.Column == index && seat.Issue is null))), column + 1);
            }
        for (int row = 0; row < settings.Rows; row++)
        {
            if (rowGroups)
            {
                int index = row;
                Put(board, Button($"แถว {row + 1}", "list-check", () => Choose(map.Seats.Where(seat => seat.Row == index && seat.Issue is null))), 0, row + 1);
            }
            for (int column = 0; column < settings.Columns; column++)
            {
                var cell = new RoomCell(row, column);
                var seat = seats.GetValueOrDefault(cell);
                bool administrator = cell == settings.Administrator;
                bool aisle = aisles.Contains(cell);
                var tile = Tile(seat, administrator, aisle, doors.Contains(cell));
                cells.Add(cell, tile);
                Put(board, tile, column + 1, row + 1);
                Attach(tile, cell, seat, administrator);
            }
        }
        Put(room, board, 2, 2);
        if (settings.AdministratorDock is { } placement) RenderAdministratorDock(placement);
        var (caption, col, line) = settings.Front switch
        {
            RoomFront.Right => ("← หน้าห้อง", 4, 2),
            RoomFront.Bottom => ("↑ หน้าห้อง", 2, 4),
            RoomFront.Left => ("หน้าห้อง →", 0, 2),
            _ => ("หน้าห้อง ↓", 2, 0)
        };
        var label = theme.Text(caption, 15, theme.Accent, bold: true);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        var marker = Box(theme.Soft, label, 8, new Thickness(8), theme.Line);
        marker.Margin = SideMargin(settings.Front);
        Put(room, marker, col, line);

        tray.Children.Clear();
        foreach (var seat in map.Seats.Where(seat => seat.Cell is null))
        {
            var tile = Tile(seat, false, false);
            tray.Children.Add(tile);
            Attach(tile, null, seat, false);
        }
        unplacedPanel.IsVisible = tray.Children.Count > 0;
    }

    private void RenderAdministratorDock(RoomAdministratorDock placement)
    {
        var tile = Tile(null, true, false);
        tile.Margin = SideMargin(placement.Side);
        bool across = placement.Side is RoomFront.Top or RoomFront.Bottom;
        tile.HorizontalAlignment = across ? placement.Alignment switch
        {
            RoomDockAlignment.Start => HorizontalAlignment.Left,
            RoomDockAlignment.End => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        } : HorizontalAlignment.Center;
        tile.VerticalAlignment = !across ? placement.Alignment switch
        {
            RoomDockAlignment.Start => VerticalAlignment.Top,
            RoomDockAlignment.End => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center
        } : VerticalAlignment.Center;
        ToolTip.SetTip(tile, "ตำแหน่งเครื่องผู้ดูแลแยกจากโต๊ะผู้ใช้");
        var (column, row) = placement.Side switch
        {
            RoomFront.Right => (3, 2), RoomFront.Bottom => (2, 3),
            RoomFront.Left => (1, 2), _ => (2, 1)
        };
        Put(room, tile, column, row);
        Attach(tile, null, null, true);
    }

    private static Thickness SideMargin(RoomFront side) => side switch
    {
        RoomFront.Right => new Thickness(6, 0, 0, 0),
        RoomFront.Bottom => new Thickness(0, 6, 0, 0),
        RoomFront.Left => new Thickness(0, 0, 6, 0),
        _ => new Thickness(0, 0, 0, 6)
    };

    private Border Tile(RoomSeat? seat, bool administrator, bool aisle, bool door = false)
    {
        var desk = seat is null ? null : devices.GetValueOrDefault(seat.Device);
        bool online = desk?.Online == true;
        bool occupied = online && desk!.Entry is EntryState.Student or EntryState.Guest;
        bool highlighted = seat is not null && (selected.Contains(seat.Device) || moving?.Seat?.Device == seat.Device);
        var title = administrator ? "ผู้ดูแล" : door ? "ประตู" : aisle ? "ทางเดิน" : seat?.Device.ToUpperInvariant() ?? "โต๊ะว่าง";
        var status = !online ? "ออฟไลน์" : occupied ? "ออนไลน์ · มีผู้ใช้" :
            desk!.Entry == EntryState.Waiting ? "ออนไลน์ · ว่าง" : "ออนไลน์";
        var (fill, edge, ink) = door ? (theme.Dark ? "#472F1B" : "#FFF1D9", theme.Warn, theme.Warn) :
            (administrator, aisle, seat is null, seat?.Issue is not null, online, occupied) switch
        {
            (true, _, _, _, _, _) => (theme.Dark ? "#214E95" : "#2754A4",
                theme.Dark ? "#84ADFF" : "#1B3770", "#FFFFFF"),
            (_, true, _, _, _, _) => (theme.Dark ? "#132E3A" : "#E5F4F7",
                theme.Dark ? "#477D90" : "#82B6C3", theme.Dark ? "#B1E4EE" : "#235B6C"),
            (_, _, true, _, _, _) => (theme.Dark ? "#16243A" : "#F5F7FC", theme.Dark ? "#425571" : "#C9D5E5", theme.Muted),
            (_, _, _, true, _, _) => (theme.Dark ? "#402D20" : "#FFF1D9", theme.Dark ? "#A9703C" : "#C78B43", theme.Warn),
            (_, _, _, _, false, _) => (theme.Dark ? "#303947" : "#E5EAF1", theme.Dark ? "#78889E" : "#9DAABA", theme.Ink),
            (_, _, _, _, _, true) => (theme.Dark ? "#34284B" : "#F0E6FC", theme.Dark ? "#A284D0" : "#A180CF",
                theme.Dark ? "#F1DBFF" : "#4D2B79"),
            _ => (theme.Dark ? "#19382F" : "#DDF6EB", theme.Dark ? "#579C84" : "#559C82",
                theme.Dark ? "#D5F5E7" : "#154F39")
        };
        var titleLabel = SingleLine(title, 14, ink, bold: seat is not null || administrator || aisle || door);
        var captions = Column(2, administrator ? Row(5, Icon("monitor", ink, 17), titleLabel)
            : door ? Row(5, Icon("login-2", ink, 17), titleLabel) : titleLabel);
        var details = new List<string>();
        if (seat is not null)
        {
            var statusDot = new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 6, Height = 6, Fill = Paint(online ? theme.Success : theme.Muted),
                VerticalAlignment = VerticalAlignment.Center
            };
            var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 4 };
            Put(statusRow, statusDot, 0);
            Put(statusRow, SingleLine(status, 12, ink), 1);
            captions.Children.Add(statusRow);
            if (seat.Issue is { } note) details.Add($"รอซ่อม · {note}");
            if (desk?.LockExpires is { } unlock) details.Add($"คืนการล็อก {unlock.ToLocalTime():HH:mm:ss}");
            if (desk?.WebExpires is { } reopen) details.Add($"คืนกฎเว็บ {reopen.ToLocalTime():HH:mm:ss}");
            if (details.Count != 0) captions.Children.Add(SingleLine(details[0], 11, theme.Warn));
        }
        var tile = Box(fill, captions, 9, new Thickness(7), highlighted ? theme.Accent : edge);
        tile.Width = TileWidth;
        tile.Height = TileHeight;
        tile.ClipToBounds = true;
        if (highlighted) tile.BorderThickness = new Thickness(2);
        AutomationProperties.SetName(tile, seat is null ? title : $"{title} · {status}");
        if (seat is not null)
        {
            details.Insert(0, desk?.Name ?? title);
            ToolTip.SetTip(tile, string.Join(Environment.NewLine, details));
        }
        return tile;
    }

    private TextBlock SingleLine(string text, int size, string color, bool bold = false)
    {
        var label = theme.Text(text, size, color, bold);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        return label;
    }

    private void Attach(Border tile, RoomCell? cell, RoomSeat? seat, bool administrator)
    {
        if (!Editing && seat is null) return;
        tile.Focusable = true;
        Point start = default;
        tile.PointerPressed += (_, args) =>
        {
            if (!isActive() || saving || !args.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
            start = args.GetPosition(this);
            dragging = true;
            args.Pointer.Capture(tile);
            args.Handled = true;
        };
        tile.PointerCaptureLost += (_, _) => dragging = false;
        tile.PointerReleased += (_, args) =>
        {
            if (!dragging || args.Pointer.Captured != tile) return;
            dragging = false;
            args.Pointer.Capture(null);
            if (!isActive()) return;
            var end = args.GetPosition(this);
            if (Editing && tool.SelectedIndex == (int)MapTool.Move && (seat is not null || administrator) &&
                Math.Abs(end.X - start.X) + Math.Abs(end.Y - start.Y) >= 8)
            {
                var target = cells.FirstOrDefault(item =>
                {
                    var point = args.GetPosition(item.Value);
                    return new Rect(item.Value.Bounds.Size).Contains(point);
                }).Key;
                if (target is not null) MoveTo(new(seat, administrator), target);
            }
            else Pick(cell, seat, administrator);
        };
        tile.KeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Space) || !isActive() || saving) return;
            Pick(cell, seat, administrator);
            args.Handled = true;
        };
    }

    private void Pick(RoomCell? cell, RoomSeat? seat, bool administrator)
    {
        if (working is not { } map) { if (seat is not null) Choose([seat]); return; }
        var mode = (MapTool)tool.SelectedIndex;
        if (mode is MapTool.Aisle or MapTool.Door && cell is not null)
        {
            if (seat is not null || administrator) { feedback("ย้ายเครื่องออกจากช่องนี้ก่อน"); return; }
            if (mode == MapTool.Door && !map.Settings.IsBoundary(cell)) { feedback("เลือกช่องที่ขอบห้องเพื่อวางประตู"); return; }
            var settings = map.Settings;
            working = map with { Settings = settings with
            {
                Aisles = ToggleStructure(settings.Aisles, cell, mode == MapTool.Aisle),
                Doors = ToggleStructure(settings.DoorCells, cell, mode == MapTool.Door)
            } };
            feedback("");
        }
        else if (mode == MapTool.Administrator && cell is not null)
        {
            if (seat is not null || map.Settings.Aisles.Contains(cell) || map.Settings.DoorCells.Contains(cell))
            { feedback("เลือกโต๊ะว่างสำหรับเครื่องผู้ดูแล"); return; }
            working = map with { Settings = map.Settings with { Administrator = cell, AdministratorDock = null } };
            feedback("วางเครื่องผู้ดูแลแล้ว กดบันทึกแผนผังเพื่อใช้ตำแหน่งนี้");
        }
        else if (mode == MapTool.Move)
        {
            if (moving is { } source && cell is not null && source.Seat?.Cell != cell &&
                (!source.Administrator || map.Settings.Administrator != cell))
            { MoveTo(source, cell); return; }
            moving = seat is not null || administrator ? new(seat, administrator) : null;
        }
        Render();
    }

    private static RoomCell[] ToggleStructure(RoomCell[] cells, RoomCell cell, bool add) =>
        cells.Contains(cell) ? cells.Where(item => item != cell).ToArray() : add ? [.. cells, cell] : cells;

    private void MoveTo(Move source, RoomCell target)
    {
        if (working is not { } map) return;
        var settings = map.Settings;
        if (settings.Aisles.Contains(target)) { feedback("ช่องนี้เป็นทางเดิน เลือกโต๊ะอื่น"); return; }
        if (settings.DoorCells.Contains(target)) { feedback("ช่องนี้เป็นประตู เลือกโต๊ะอื่น"); return; }
        var other = map.Seats.FirstOrDefault(seat => seat.Cell == target);
        if (source.Administrator)
        {
            if (settings.Administrator == target) return;
            var previous = settings.Administrator;
            if (previous is null && other is not null) { feedback("เลือกโต๊ะว่างสำหรับเครื่องผู้ดูแล"); return; }
            settings = settings with { Administrator = target, AdministratorDock = null };
            working = map with { Settings = settings, Seats = map.Seats.Select(seat => seat == other ? seat.At(previous) : seat).ToArray() };
        }
        else if (source.Seat is { } placed && placed.Cell != target)
        {
            if (settings.Administrator == target)
            {
                if (placed.Cell is null) { feedback("ย้ายเครื่องผู้ดูแลไปโต๊ะว่างก่อน"); return; }
                settings = settings with { Administrator = placed.Cell };
            }
            working = map with
            {
                Settings = settings,
                Seats = map.Seats.Select(seat => seat.Device == placed.Device ? seat.At(target) : seat == other ? seat.At(placed.Cell) : seat).ToArray()
            };
        }
        moving = null;
        feedback("");
        Render();
    }

    private void RefreshEditorButtons()
    {
        adminDockControls.IsVisible = working?.Settings.AdministratorDock is not null;
        removeAdmin.IsEnabled = working?.Settings is { } settings &&
            (settings.Administrator is not null || settings.AdministratorDock is not null);
        unplace.IsEnabled = moving?.Seat?.Cell is not null;
    }

    private Button Button(string caption, string icon, Action click, bool primary = false)
    {
        var button = theme.Action(caption, icon, primary);
        button.Click += (_, _) => { if (isActive() && !saving) click(); };
        return button;
    }

    private Control Field(string label, Control input) => Column(3, theme.Text(label, 12, theme.Muted), input);

    private static Viewbox Fit(Control content) => new()
    {
        Child = content, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, ClipToBounds = true
    };

    private static WrapPanel Flow(params Control[] children)
    {
        var panel = new WrapPanel { ItemSpacing = 7, LineSpacing = 5 };
        panel.Children.AddRange(children);
        return panel;
    }
}
