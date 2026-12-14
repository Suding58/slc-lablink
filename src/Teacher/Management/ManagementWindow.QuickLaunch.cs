using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class ManagementWindow
{
    private enum QuickKind { Website, Program }
    private sealed record QuickItem(Guid Id, QuickKind Kind, string Title, string Target, string Description);
    private sealed record ProgramChoice(ManagedProgram Program, int Installed);
    private const int QuickLimit = 80;
    private readonly string quickPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductIdentity.Name, "Teacher", "quick-launch.json");
    private QuickItem[] quickItems = [];
    private bool editingQuick;
    private bool quickReadable = true;
    private DesktopTheme QuickTheme() => new() { Dark = ActualThemeVariant == ThemeVariant.Dark };

    private void LoadQuickLaunch()
    {
        try
        {
            if (File.Exists(quickPath))
            {
                if (new FileInfo(quickPath).Length > 600_000) throw new InvalidDataException();
                var stored = JsonSerializer.Deserialize<QuickItem[]>(File.ReadAllText(quickPath), Config.Json);
                if (stored is not { Length: <= QuickLimit } || !stored.All(ValidQuickItem) ||
                    stored.Select(item => item.Id).Distinct().Count() != stored.Length)
                    throw new InvalidDataException();
                quickItems = stored;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            quickReadable = false;
            WindowFeedback.Show(this, "เปิดรายการด่วนที่บันทึกไว้ไม่ได้");
            Program.Journal.Write("quick_launch_load_error", error: error);
        }
        ActualThemeVariantChanged += (_, _) => DrawQuickLaunch();
        DrawQuickLaunch();
    }

    private static bool ValidQuickItem(QuickItem? item) =>
        item is { Id: var id, Title.Length: > 0 and <= 150, Description.Length: <= 200 } && id != Guid.Empty &&
        !item.Title.Any(char.IsControl) && !item.Description.Any(char.IsControl) &&
        (item.Kind switch
        {
            QuickKind.Website => AccessSettings.WebUri(item.Target) is not null,
            QuickKind.Program => AccessSettings.ValidApp(item.Target),
            _ => false
        });

    private bool SaveQuickLaunch(QuickItem[] next)
    {
        if (!quickReadable) { WindowFeedback.Show(this, "อ่านรายการเดิมไม่ได้ จึงบันทึกการแก้ไขไม่ได้"); return false; }
        var temporary = quickPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(quickPath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Config.Json));
            File.Move(temporary, quickPath, overwrite: true);
            quickItems = next;
            DrawQuickLaunch();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            WindowFeedback.Show(this, "บันทึกรายการเปิดด่วนไม่ได้");
            Program.Journal.Write("quick_launch_save_error", error: error);
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void DrawQuickLaunch()
    {
        var theme = QuickTheme();
        QuickLaunchItems.Children.Clear();
        QuickLaunchEmpty.IsVisible = quickItems.Length == 0;
        foreach (var item in quickItems)
        {
            bool web = item.Kind == QuickKind.Website;
            var title = theme.Text(item.Title, 16, bold: true);
            var subtitle = theme.Text(item.Description.Length > 0 ? item.Description :
                web ? new Uri(item.Target).Host : "โปรแกรม", 13, theme.Muted);
            title.TextTrimming = subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
            title.TextWrapping = subtitle.TextWrapping = TextWrapping.NoWrap;
            var launch = theme.Action("เปิด", "round-arrow-right", primary: true);
            ToolTip.SetTip(launch, $"เปิด{item.Title}บนเครื่องที่เลือก");
            launch.Click += async (_, _) => await Send(web ? DeviceAction.OpenWeb : DeviceAction.OpenApp, Selected(), item.Target, null);
            var settingsMenu = new MenuFlyout();
            var edit = new MenuItem { Header = "แก้ไข", Icon = Icon("settings-minimalistic", theme.Accent, 16) };
            var remove = new MenuItem { Header = "ลบรายการ", Icon = Icon("close-circle", theme.Accent, 16) };
            edit.Click += async (_, _) => await EditQuickLaunch(item.Kind, item);
            remove.Click += async (_, _) =>
            {
                if (await Confirm($"ลบ «{item.Title}» จากรายการเปิดด่วนหรือไม่", "ลบรายการเปิดด่วน"))
                    SaveQuickLaunch(quickItems.Where(entry => entry.Id != item.Id).ToArray());
            };
            settingsMenu.Items.Add(edit);
            settingsMenu.Items.Add(remove);
            var options = theme.IconAction("จัดการรายการ", Icon("menu-dots", theme.Accent, 18), () => { }, 35);
            options.Flyout = settingsMenu;
            var emblem = Box(theme.Soft, Icon(web ? "global" : "widget-2", theme.Accent, 20), 8, new Thickness(8));
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
            Put(top, emblem, 0);
            Put(top, Column(1, title, subtitle), 1);
            Put(top, options, 2);
            var card = theme.GlassCard(Column(9, top, launch), 13, new Thickness(11));
            card.Width = 226;
            card.Margin = new Thickness(0, 0, 8, 8);
            QuickLaunchItems.Children.Add(card);
        }
    }

    private async void OnAddQuickProgram(object? sender, RoutedEventArgs args) => await EditQuickLaunch(QuickKind.Program, null);
    private async void OnAddQuickWeb(object? sender, RoutedEventArgs args) => await EditQuickLaunch(QuickKind.Website, null);

    private async Task EditQuickLaunch(QuickKind kind, QuickItem? current)
    {
        if (editingQuick || disposed) return;
        if (current is null && quickItems.Length >= QuickLimit) { WindowFeedback.Show(this, "รายการเปิดด่วนเต็มแล้ว"); return; }
        editingQuick = true;
        try
        {
            var result = kind == QuickKind.Website ? await EditWebsite(current) : await EditProgram(current);
            if (result is null || disposed || !ValidQuickItem(result)) return;
            var next = current is null ? [..quickItems, result] :
                quickItems.Select(item => item.Id == result.Id ? result : item).ToArray();
            if (SaveQuickLaunch(next)) Feedback.Text = "บันทึกรายการเปิดด่วนแล้ว";
        }
        finally { editingQuick = false; }
    }

    private async Task<QuickItem?> EditWebsite(QuickItem? current)
    {
        var theme = QuickTheme();
        var url = theme.Input("URL เว็บไซต์", "เช่น www.example.org");
        var title = theme.Input("ชื่อที่แสดง");
        var description = theme.Input("คำอธิบาย", "ไม่บังคับ");
        url.MaxLength = 2048; title.MaxLength = 150; description.MaxLength = 200;
        url.Text = current?.Target;
        title.Text = current?.Title;
        description.Text = current?.Description;
        var hint = theme.Text("", 13, theme.Warn);
        var preview = theme.Action("เปิดดู", "global");
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var save = theme.Action("บันทึกเว็บไซต์", "check-circle", primary: true);
        save.IsDefault = true;
        var actions = Row(8, cancel, save);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var websiteAddress = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Put(websiteAddress, url, 0);
        Put(websiteAddress, preview, 1);
        var caption = current is null ? "เพิ่มเว็บไซต์" : "แก้ไขเว็บไซต์";
        var dialog = QuickDialog(theme, caption, Column(10, theme.Text(caption, 25, bold: true),
            Column(4, theme.Text("URL", 14, bold: true), websiteAddress), Column(4, theme.Text("ชื่อที่แสดง", 14, bold: true), title),
            Column(4, theme.Text("คำอธิบาย", 14, bold: true), description), hint, actions), 525);
        dialog.Opened += (_, _) => url.Focus();
        cancel.Click += (_, _) => dialog.Close(null);
        Uri? ReadAddress()
        {
            var input = url.Text?.Trim() ?? "";
            var endpoint = AccessSettings.WebUri(input.Contains("://", StringComparison.Ordinal) ? input : "https://" + input);
            hint.Text = endpoint is null ? "กรอกที่อยู่เว็บไซต์ที่เปิดผ่าน HTTP หรือ HTTPS ได้" : "";
            return endpoint;
        }
        preview.Click += (_, _) =>
        {
            if (ReadAddress() is not { } endpoint) return;
            try
            {
                using var opened = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(endpoint.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            { hint.Text = "เปิดเว็บไซต์บนเครื่องผู้ดูแลไม่ได้"; }
        };
        save.Click += (_, _) =>
        {
            if (ReadAddress() is not { } endpoint) return;
            var label = title.Text?.Trim();
            dialog.Close(new QuickItem(current?.Id ?? Guid.NewGuid(), QuickKind.Website,
                string.IsNullOrEmpty(label) ? endpoint.IdnHost : label, endpoint.AbsoluteUri, description.Text?.Trim() ?? ""));
        };
        return await dialog.ShowDialog<QuickItem?>(OwnerWindow);
    }

    private async Task<QuickItem?> EditProgram(QuickItem? current)
    {
        var targets = Selected();
        var online = targets.Where(desk => desk.Online).ToArray();
        if (online.Length == 0 && current is null) { WindowFeedback.Show(this, "เลือกเครื่องผู้ใช้ที่ออนไลน์เพื่ออ่านรายการโปรแกรม"); return null; }
        Feedback.Text = online.Length > 0 ? "กำลังอ่านรายการโปรแกรมของเครื่องผู้ใช้" : "";
        var snapshots = await ReadInventories(online);
        if (!active || !targets.SequenceEqual(Selected())) return null;
        var programs = snapshots.SelectMany(snapshot => snapshot.Inventory?.Programs ?? [])
            .GroupBy(program => program.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ProgramChoice(group.First(), group.Count()))
            .OrderBy(choice => choice.Program.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Feedback.Text = "";
        if (programs.Length == 0 && current is null)
        {
            WindowFeedback.Show(this, "ยังไม่มีรายการโปรแกรมจากเครื่องที่เลือก ลองอีกครั้งหลังเครื่องรายงานข้อมูล");
            return null;
        }

        var theme = QuickTheme();
        var search = theme.Input("ค้นหาจากชื่อโปรแกรม", "เช่น Notepad หรือ Calculator");
        var description = theme.Input("คำอธิบาย", "ไม่บังคับ");
        description.MaxLength = 200;
        description.Text = current?.Description;
        var desktop = new RadioButton { Content = "แอปเดสก์ท็อป", GroupName = "QuickProgramKind", IsChecked = true };
        var store = new RadioButton { Content = "Microsoft Store", GroupName = "QuickProgramKind" };
        var list = new ListBox { Height = 226 };
        list.ItemTemplate = new FuncDataTemplate<ProgramChoice>((choice, _) => choice is null ? null :
            Row(10, Box(theme.Soft, Icon(choice.Program.StoreApp ? "widget-2" : "monitor", theme.Accent, 19), 8, new Thickness(8)),
                Column(2, theme.Text(choice.Program.Name, 15, bold: true),
                    theme.Text($"ติดตั้งใน {choice.Installed}/{online.Length} เครื่องออนไลน์", 12, theme.Muted))));
        var hint = theme.Text("", 13, theme.Muted);
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var save = theme.Action("บันทึกโปรแกรม", "check-circle", primary: true);
        save.IsDefault = true;
        var actions = Row(8, cancel, save);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var caption = current is null ? "เลือกโปรแกรม" : "แก้ไขโปรแกรม";
        var dialog = QuickDialog(theme, caption, Column(9, theme.Text(caption, 25, bold: true),
            Row(14, desktop, store), search, Box(theme.Surface, list, 12, new Thickness(5), theme.Line),
            hint, Column(4, theme.Text("คำอธิบาย", 14, bold: true), description), actions), 550);
        void Filter()
        {
            var old = (list.SelectedItem as ProgramChoice)?.Program.Id ?? current?.Target;
            var options = programs.Where(choice => choice.Program.StoreApp == (store.IsChecked == true) &&
                choice.Program.Name.Contains(search.Text?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemsSource = options;
            list.SelectedItem = options.FirstOrDefault(choice => choice.Program.Id == old);
            hint.Text = options.Length == 0 ? "ไม่พบโปรแกรมในรายการนี้" : $"พบ {options.Length} โปรแกรม";
            save.IsEnabled = list.SelectedItem is ProgramChoice || current is not null;
        }
        foreach (var type in new[] { desktop, store }) type.IsCheckedChanged += (_, _) => Filter();
        search.TextChanged += (_, _) => Filter();
        list.SelectionChanged += (_, _) => save.IsEnabled = list.SelectedItem is ProgramChoice || current is not null;
        if (programs.FirstOrDefault(choice => choice.Program.Id == current?.Target)?.Program.StoreApp == true) store.IsChecked = true;
        Filter();
        dialog.Opened += (_, _) => search.Focus();
        cancel.Click += (_, _) => dialog.Close(null);
        save.Click += (_, _) =>
        {
            var selected = (list.SelectedItem as ProgramChoice)?.Program;
            if (selected is null && current is null) return;
            dialog.Close(new QuickItem(current?.Id ?? Guid.NewGuid(), QuickKind.Program, selected?.Name ?? current!.Title,
                selected?.Id ?? current!.Target, description.Text?.Trim() ?? ""));
        };
        return await dialog.ShowDialog<QuickItem?>(OwnerWindow);
    }

    private static Window QuickDialog(DesktopTheme theme, string caption, Control content, double width)
    {
        var dialog = new Window { Title = caption, Width = width, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = WindowIcon(),
            Content = new Border { Child = content, Padding = new Thickness(21) } };
        theme.Apply(dialog);
        return dialog;
    }
}
