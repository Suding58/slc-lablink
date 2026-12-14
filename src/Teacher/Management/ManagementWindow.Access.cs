using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class ManagementWindow
{
    private sealed class AccessDraft
    {
        public Dictionary<AccessMode, string[]> Lists { get; } = [];
        public int EnabledCount { get; set; }
        public bool Mixed { get; set; }
    }

    private sealed record PolicyProgram(string Name, string Process);
    private static readonly AccessMode[] ListModes = [AccessMode.AllowOnly, AccessMode.BlockListed];
    private readonly AccessDraft webDraft = new();
    private readonly AccessDraft appDraft = new();
    private readonly Dictionary<string, string> appLabels = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DevicePolicyStatus> policyResults = new(StringComparer.Ordinal);
    private int policyRevision;
    private bool checkingPolicyResults;
    private bool resultUnavailable;
    private bool displayingPolicy;
    private bool policyLoaded;
    private bool savingPolicy;

    private void InitializeAccess()
    {
        WebAccess.Configure(true);
        AppAccess.Configure(false);
        WebAccess.ModeChanged += () => OnModeChanged(true);
        AppAccess.ModeChanged += () => OnModeChanged(false);
        WebAccess.SwitchChanged += async () => await SetPolicy(true);
        AppAccess.SwitchChanged += async () => await SetPolicy(false);
        WebAccess.RequestEntry += text => AddRuleEntry(true, text);
        AppAccess.RequestEntry += async text => await ChoosePolicyApp(text);
        WebAccess.RemoveEntry += value => RemoveRuleEntry(true, value);
        AppAccess.RemoveEntry += value => RemoveRuleEntry(false, value);
        DisplayPolicy([]);
    }

    private AccessPolicyEditor Editor(bool web) => web ? WebAccess : AppAccess;
    private AccessDraft Draft(bool web) => web ? webDraft : appDraft;

    private void OnAccessKind(object sender, RoutedEventArgs args)
    {
        if (WebAccess is null || AppAccess is null || sender is not RadioButton { IsChecked: true }) return;
        WebAccess.IsVisible = ReferenceEquals(sender, WebAccessTab);
        AppAccess.IsVisible = !WebAccess.IsVisible;
    }

    private void OnToolsChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CommandResults is null || !ReferenceEquals(args.Source, ToolTabs)) return;
        CommandResults.IsVisible = ToolTabs.SelectedIndex > 0;
        if (!CommandResults.IsVisible && active) _ = RefreshPolicyResults();
    }

    private void UpdateAccessTargets(Desk[] selected)
    {
        var online = selected.Count(desk => desk.Online);
        AccessCount.Text = $"{selected.Length} เครื่อง";
        AccessOnline.Text = $"ออนไลน์ {online}";
        AccessOffline.Text = $"ออฟไลน์ {selected.Length - online}";
        ShowPolicyResults(selected);
    }

    private async Task LoadPolicy()
    {
        var revision = ++policyRevision;
        var targets = Selected();
        policyLoaded = false;
        WebAccess.ShowError(null);
        AppAccess.ShowError(null);
        RefreshPolicyControls();
        if (targets.Length == 0) { DisplayPolicy([]); return; }
        if (savingPolicy) return;
        try
        {
            var values = await api.Get<Dictionary<string, AccessSettings>>("api/teacher/tools/policy", lifetime.Token);
            if (revision != policyRevision || !active) return;
            DisplayPolicy(targets.Select(desk => values.GetValueOrDefault(desk.Id, AccessSettings.Open)).ToArray());
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            if (revision != policyRevision || !active) return;
            Classroom.Desktop.WindowFeedback.Show(this, "อ่านกฎไม่ได้ ลองเลือกเครื่องอีกครั้ง");
        }
    }

    private void DisplayPolicy(AccessSettings[] policies)
    {
        displayingPolicy = true;
        try
        {
            ReadPolicySide(true);
            ReadPolicySide(false);
        }
        finally { displayingPolicy = false; }
        policyLoaded = policies.Length > 0;
        RefreshPolicyControls();

        void ReadPolicySide(bool web)
        {
            AccessMode Mode(AccessSettings value) => web ? value.Web : value.Apps;
            string[] Entries(AccessSettings value, AccessMode mode) => web ? value.WebList(mode) : value.AppList(mode);
            var editor = Editor(web);
            var draft = Draft(web);
            var first = policies.FirstOrDefault() ?? AccessSettings.Open;
            draft.Lists.Clear();
            foreach (var mode in ListModes)
            {
                var entries = Entries(first, mode);
                if (policies.All(policy => Entries(policy, mode).SequenceEqual(entries))) draft.Lists[mode] = entries;
            }
            draft.Mixed = policies.Any(policy => Mode(policy) != Mode(first)) || draft.Lists.Count != ListModes.Length;
            draft.EnabledCount = policies.Count(policy => policy.Enabled(web));
            editor.Mode = !draft.Mixed && Mode(first) != AccessMode.Open ? Mode(first) : null;
            editor.IsOn = draft.EnabledCount > 0;
            editor.ClearDraftInput();
        }
    }

    private void RefreshPolicyControls()
    {
        var total = Selected().Length;
        UpdateSide(true);
        UpdateSide(false);

        void UpdateSide(bool web)
        {
            var editor = Editor(web);
            var draft = Draft(web);
            var ready = active && policyLoaded && !savingPolicy && total > 0;
            var caption = total == 0 ? "เลือกเครื่องผู้ใช้เพื่อจัดการกฎ"
                : savingPolicy ? "กำลังบันทึกกฎ"
                : !policyLoaded ? "กำลังอ่านสถานะกฎ"
                : draft.EnabledCount == 0 ? (draft.Mixed ? "ปิดกฎ · เลือกกฎร่วมสำหรับเครื่องที่เลือก" : "ปิดกฎ · เข้าได้ทั้งหมด")
                : draft.EnabledCount != total ? $"เปิดบางเครื่อง · {draft.EnabledCount}/{total}"
                : draft.Mixed ? "เปิดกฎ · แต่ละเครื่องใช้กฎต่างกัน"
                : editor.Mode switch
                {
                    AccessMode.AllowOnly => "อนุญาตเฉพาะรายการที่กำหนด",
                    AccessMode.BlockListed => "บล็อกเฉพาะรายการที่กำหนด",
                    AccessMode.BlockAll => "เปิดกฎบล็อกทั้งหมด",
                    _ => "เปิดกฎ · ปิดสวิตช์ก่อนแก้ไข"
                };
            editor.SetState(ready, ready && draft.EnabledCount == 0, caption);
            ShowCatalog(web);
        }
    }

    private void OnModeChanged(bool web)
    {
        if (displayingPolicy) return;
        Editor(web).ClearDraftInput();
        Editor(web).ShowError(null);
        ShowCatalog(web);
    }

    private void ShowCatalog(bool web)
    {
        var editor = Editor(web);
        var entries = editor.Mode is { } mode ? Draft(web).Lists.GetValueOrDefault(mode, []) : [];
        editor.ShowCatalog(entries, name => appLabels.GetValueOrDefault(AccessSettings.AppName(name)));
    }

    private bool AddRuleEntry(bool web, string input, string? label = null)
    {
        var editor = Editor(web);
        if (!editor.Editable || editor.Mode is not (AccessMode.AllowOnly or AccessMode.BlockListed)) return false;
        var mode = editor.Mode.Value;
        var value = web ? AccessSettings.NormalizeWebEntry(input) : input.Trim();
        if (web ? AccessSettings.WebPattern(value) is null : !ValidProcess(value))
        {
            editor.ShowError(web ? "กรอกชื่อโดเมนหรือ URL แบบ HTTP/HTTPS" : "กรอกชื่อไฟล์ของแอป เช่น notepad.exe");
            return false;
        }
        var lists = Draft(web).Lists;
        var current = lists.GetValueOrDefault(mode, []);
        if (current.Any(entry => web ? AccessSettings.NormalizeWebEntry(entry) == value
            : string.Equals(AccessSettings.AppName(entry), AccessSettings.AppName(value), StringComparison.OrdinalIgnoreCase)))
        {
            editor.ShowError("รายการนี้มีอยู่แล้ว");
            return false;
        }
        if (current.Length >= 50)
        {
            editor.ShowError("เพิ่มได้สูงสุด 50 รายการต่อกฎ");
            return false;
        }
        if (!web && label is not null) appLabels[AccessSettings.AppName(value)] = label;
        lists[mode] = [..current, value];
        editor.ShowError(null);
        editor.ClearEntry();
        ShowCatalog(web);
        return true;
    }

    private static bool ValidProcess(string input) => AccessSettings.ValidApp(input) && AccessSettings.AppName(input).Length > 0;

    private void RemoveRuleEntry(bool web, string value)
    {
        var editor = Editor(web);
        if (!editor.Editable || editor.Mode is not { } mode) return;
        var lists = Draft(web).Lists;
        lists[mode] = lists.GetValueOrDefault(mode, []).Where(entry => entry != value).ToArray();
        editor.ShowError(null);
        ShowCatalog(web);
    }

    private async Task SetPolicy(bool web)
    {
        if (!active || !policyLoaded || displayingPolicy || savingPolicy) return;
        var targets = Selected();
        if (targets.Length == 0) return;
        var editor = Editor(web);
        var draft = Draft(web);
        var enabled = editor.IsOn;
        AccessSettings? policy = null;
        if (enabled)
        {
            if (editor.Mode is not { } mode)
            {
                RestoreSwitch();
                editor.ShowError("เลือกรูปแบบการเข้าถึงก่อนเปิดกฎ");
                return;
            }
            if (mode is AccessMode.AllowOnly or AccessMode.BlockListed && draft.Lists.GetValueOrDefault(mode, []).Length == 0)
            {
                RestoreSwitch();
                editor.ShowError("เพิ่มอย่างน้อยหนึ่งรายการ หรือเลือกบล็อกทั้งหมด");
                return;
            }
            var allow = draft.Lists.GetValueOrDefault(AccessMode.AllowOnly);
            var block = draft.Lists.GetValueOrDefault(AccessMode.BlockListed);
            var entries = mode is AccessMode.AllowOnly or AccessMode.BlockListed ? draft.Lists[mode] : [];
            policy = web
                ? AccessSettings.Open with { Web = mode, Websites = entries, AllowedWebsites = allow, BlockedWebsites = block }
                : AccessSettings.Open with { Apps = mode, Applications = entries, AllowedApplications = allow, BlockedApplications = block };
            if (!policy.Valid())
            {
                RestoreSwitch();
                editor.ShowError("ตรวจรายการที่กรอกก่อนเปิดกฎ");
                return;
            }
        }
        var revision = policyRevision;
        var ids = targets.Select(desk => desk.Id).ToArray();
        savingPolicy = true;
        editor.ShowError(null);
        RefreshPolicyControls();
        try
        {
            await api.Post("api/teacher/tools/policy", new PolicyRequest(ids, policy, WebOnly: web, AppsOnly: !web, Enabled: enabled, DurationSeconds: web && enabled ? editor.DurationSeconds : null), lifetime.Token);
            if (active && revision == policyRevision)
            {
                draft.EnabledCount = enabled ? targets.Length : 0;
                if (enabled) draft.Mixed = false;
                foreach (var id in ids)
                {
                    var previous = policyResults.GetValueOrDefault(id, new(id, "pending", "pending"));
                    policyResults[id] = web ? previous with { Web = "pending" } : previous with { Apps = "pending" };
                }
                ShowPolicyResults(Selected());
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (active && revision == policyRevision)
            {
                RestoreSwitch();
                editor.ShowError("เปลี่ยนสถานะกฎไม่ได้ ตรวจการเชื่อมต่อแล้วลองอีกครั้ง");
            }
        }
        finally
        {
            savingPolicy = false;
            if (active)
            {
                if (revision != policyRevision) await LoadPolicy();
                else RefreshPolicyControls();
                await RefreshPolicyResults();
            }
        }

        void RestoreSwitch()
        {
            displayingPolicy = true;
            try { editor.IsOn = draft.EnabledCount > 0; }
            finally { displayingPolicy = false; }
        }
    }

    private async Task RefreshPolicyResults()
    {
        if (!active || checkingPolicyResults || ToolTabs.SelectedIndex > 0 || Selected().Length == 0) return;
        checkingPolicyResults = true;
        try
        {
            var reported = await api.Get<DevicePolicyStatus[]>("api/teacher/tools/policy-status", lifetime.Token);
            if (!active) return;
            var previous = policyResults;
            policyResults = reported.ToDictionary(item => item.Device, StringComparer.Ordinal);
            if (!savingPolicy && Selected().Any(desk => previous.GetValueOrDefault(desk.Id)?.WebExpires is not null &&
                policyResults.GetValueOrDefault(desk.Id)?.WebExpires is null)) await LoadPolicy();
            resultUnavailable = false;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            resultUnavailable = true;
        }
        finally
        {
            checkingPolicyResults = false;
            if (active) ShowPolicyResults(Selected());
        }
    }

    private void ShowPolicyResults(Desk[] selected)
    {
        string? hint = selected.Length == 0 ? "เลือกเครื่องเพื่อดูผลการใช้กฎ" :
            resultUnavailable ? "อ่านผลรายเครื่องไม่ได้ ระบบจะลองใหม่" : null;
        WebAccess.ShowResults(selected.Select(desk => PolicyResult(desk, web: true)).ToArray(), hint);
        AppAccess.ShowResults(selected.Select(desk => PolicyResult(desk, web: false)).ToArray(), hint);
    }

    private AccessPolicyEditor.DeviceResult PolicyResult(Desk desk, bool web)
    {
        var actual = policyResults.GetValueOrDefault(desk.Id);
        var status = !desk.Online ? "offline" : resultUnavailable ? "unknown" : (web ? actual?.Web : actual?.Apps) ?? "pending";
        var (caption, detail, icon, confirmed, attention) = status switch
        {
            "applied" => ("ใช้กฎแล้ว", "เครื่องยืนยันการใช้กฎล่าสุด", "check-circle", true, false),
            "firewall-applied" => ("ใช้กฎแล้ว", "Windows Firewall ยืนยันการบล็อกเว็บทั้งหมด", "check-circle", true, false),
            "filter-applied" => ("กรองเครือข่ายแล้ว", "SLC Web Filter ใช้กฎ IP แล้ว การกรอง URL ย่อยขึ้นกับเบราว์เซอร์", "check-circle", true, false),
            "filter-partial" => ("กรองได้เฉพาะ IP", "ตรวจสอบกฎของเบราว์เซอร์", "info-circle", false, true),
            "native-only" => ("ตั้งกฎระดับเบราว์เซอร์แล้ว", "ยังไม่ได้รับการยืนยันจากบริการ Windows Firewall", "info-circle", false, true),
            "classroom-applied" => ("ใช้กฎแล้ว", "เว็บห้องคอมยืนยันการใช้กฎล่าสุด", "check-circle", true, false),
            "native-written" => ("รอเบราว์เซอร์โหลดกฎ", "Windows บันทึกกฎแล้ว หากยังเข้าเว็บได้ ให้ตรวจ URLBlocklist / URLAllowlist ใน Chrome หรือ Edge และ WebsiteFilter ใน Firefox", "clock-circle", false, true),
            "open" or "classroom-open" => ("ปิดกฎ", "เครื่องยืนยันว่าปิดกฎแล้ว", "lock-unlocked", false, false),
            "failed" or "firewall-failed" => ("ใช้กฎไม่สำเร็จ", "ตรวจการตั้งค่าเบราว์เซอร์หรือบริการ Windows Firewall", "info-circle", false, true),
            "offline" => ("ออฟไลน์", "เครื่องจะรับกฎเมื่อเชื่อมต่อ", "monitor-off", false, false),
            "disconnected" or "open-classroom" or "unreported" => ("ยังไม่รายงาน", "ยังไม่มีข้อมูลยืนยันจากเครื่อง ตรวจว่าโปรแกรมผู้ใช้เป็นรุ่นล่าสุด", "info-circle", false, true),
            "unknown" => ("อ่านผลไม่ได้", "กำลังรอข้อมูลจากเซิร์ฟเวอร์", "info-circle", false, true),
            _ => ("รอเครื่องยืนยัน", "เซิร์ฟเวอร์รอรายงานการใช้กฎล่าสุด", "clock-circle", false, true)
        };
        if (web && WebIssueLabel(actual?.WebIssue) is { } issue) detail = issue;
        if (web && actual?.WebExpires is { } deadline) detail += $" · คืนกฎเดิม {deadline.ToLocalTime():HH:mm:ss}";
        return new(desk.Id.ToUpperInvariant(), caption, $"{desk.Name} · {detail}", icon, confirmed, attention);
    }

    private static string? WebIssueLabel(WebPolicyIssue? issue) => issue switch
            {
                WebPolicyIssue.BrowserManaged => "มีนโยบายเบราว์เซอร์ที่ผู้ดูแล Windows หรือองค์กรกำหนดไว้",
                WebPolicyIssue.BrowserPermission => "บัญชี Windows ไม่มีสิทธิ์แก้การตั้งค่าเบราว์เซอร์",
                WebPolicyIssue.BrowserRegistry => "อ่านหรือบันทึกการตั้งค่าเบราว์เซอร์ใน Registry ไม่สำเร็จ",
                WebPolicyIssue.BrowserServiceUnavailable => "แอปผู้ใช้เขียนกฎไม่ได้ และยังไม่มีผลจากบริการกฎรายเว็บของ SLC",
                WebPolicyIssue.BrowserAccountNotConfigured => "บริการ Firewall ทำงาน แต่ยังไม่ได้ผูกบัญชีสำหรับเขียนกฎรายเว็บ ให้ซ่อมแซมฝั่งผู้ใช้",
                WebPolicyIssue.FirewallDisabled => "Windows Firewall ปิดอยู่ในโปรไฟล์เครือข่ายที่ใช้งาน",
                WebPolicyIssue.FirewallManaged => "Group Policy ไม่อนุญาตให้เพิ่มกฎ Windows Firewall จากเครื่องนี้",
                WebPolicyIssue.FirewallController => "บริการ Firewall หา IP ของเครื่องผู้ดูแลไม่เจอ",
                WebPolicyIssue.FirewallPermission => "บริการไม่มีสิทธิ์แก้กฎ Windows Firewall",
                WebPolicyIssue.FirewallRule => "Windows ปฏิเสธการเปลี่ยนกฎ Firewall ตรวจ Log ที่เครื่องผู้ใช้",
                WebPolicyIssue.FilterDns => "แปลงชื่อเว็บไซต์เป็น IP ไม่ครบ ตรวจ DNS และชื่อโดเมนในรายการ",
                WebPolicyIssue.FilterBrowser => "ไม่พบเบราว์เซอร์ในตำแหน่งที่รองรับการกรองเครือข่าย",
                WebPolicyIssue.FilterEngine => "เปิดตัวกรอง WFP ไม่สำเร็จ ตรวจ Log การกรองเว็บ",
                _ => null
            };

    private async Task ChoosePolicyApp(string input)
    {
        if (!AppAccess.Editable || AppAccess.Mode is not { } mode) return;
        var targets = Selected();
        var ids = targets.Select(desk => desk.Id).ToArray();
        var revision = policyRevision;
        AppAccess.ShowError(null);
        var theme = QuickTheme();
        var search = theme.Input("ค้นหาแอป", "ค้นหาชื่อแอป หรือชื่อไฟล์ .exe");
        search.Text = input;
        search.MaxLength = 150;
        var choices = new ListBox { Height = 236 };
        choices.ItemTemplate = new FuncDataTemplate<PolicyProgram>((item, _) => item is null ? null :
            Row(8, Icon("widget-2", theme.Accent, 19), Column(2, theme.Text(item.Name, 15, bold: true),
                theme.Text(item.Process, 12, theme.Muted))));
        var hint = theme.Text("กำลังอ่านรายการจากเครื่องผู้ใช้", 13, theme.Muted);
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var choose = theme.Action("เพิ่มแอปที่เลือก", "check-circle", primary: true);
        var manual = theme.Action("เพิ่มตามชื่อไฟล์", "notebook");
        var actions = Row(8, cancel, manual, choose);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = QuickDialog(theme, "เลือกแอปสำหรับกฎ", Column(9, theme.Text("เลือกแอปสำหรับกฎ", 24, bold: true),
            search, Box(theme.Surface, choices, 11, new Thickness(5), theme.Line), hint, actions), 540);
        PolicyProgram[] programs = [];
        var loading = true;
        var closed = false;
        void Filter()
        {
            var query = search.Text?.Trim() ?? "";
            var shown = programs.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Process.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            choices.ItemsSource = shown;
            choices.SelectedItem = shown.FirstOrDefault();
            choose.IsEnabled = choices.SelectedItem is PolicyProgram;
            manual.IsEnabled = ValidProcess(query);
            hint.Text = loading ? "กำลังอ่านรายการจากเครื่องผู้ใช้" : shown.Length == 0
                ? "ไม่พบแอปในรายการ พิมพ์ชื่อไฟล์ .exe เพื่อเพิ่มเองได้"
                : $"พบ {shown.Length} แอปจากเครื่องที่เลือก";
        }
        search.TextChanged += (_, _) => Filter();
        choices.SelectionChanged += (_, _) => choose.IsEnabled = choices.SelectedItem is PolicyProgram;
        cancel.Click += (_, _) => dialog.Close(null);
        choose.Click += (_, _) => { if (choices.SelectedItem is PolicyProgram item) dialog.Close(item); };
        manual.Click += (_, _) =>
        {
            var value = search.Text?.Trim() ?? "";
            if (ValidProcess(value)) dialog.Close(new PolicyProgram(value, value));
        };
        dialog.Closed += (_, _) => closed = true;
        dialog.Opened += async (_, _) =>
        {
            search.Focus();
            var inventories = await ReadInventories(targets.Where(desk => desk.Online).ToArray());
            if (closed) return;
            programs = inventories.SelectMany(item => item.Inventory?.Programs ?? [])
                .Where(item => !item.StoreApp)
                .Select(item => new PolicyProgram(item.Name, item.ProcessName ?? Path.GetFileName(item.Path)))
                .Where(item => ValidProcess(item.Process))
                .DistinctBy(item => AccessSettings.AppName(item.Process), StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            loading = false;
            Filter();
        };
        Filter();
        var selected = await dialog.ShowDialog<PolicyProgram?>(OwnerWindow);
        if (selected is not null && active && revision == policyRevision && AppAccess.Mode == mode &&
            ids.SequenceEqual(Selected().Select(desk => desk.Id)))
            AddRuleEntry(false, selected.Process, selected.Name);
    }
}
