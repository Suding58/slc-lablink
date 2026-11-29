using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private sealed record WorkflowDraft(int Tab, RoomMapPanel.Draft Map, string? RoundName, Guid? Round);
    private sealed record WorkflowView(Control Content, Func<Task> Refresh, Func<WorkflowDraft> Snapshot);

    private readonly Border roomWorkflowHeading = new();
    private readonly Border roomWorkflowContent = new();
    private readonly DispatcherTimer roomWorkflowTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private WorkflowView? roomWorkflowView;

    private void UpdateRoomWorkflow()
    {
        if (!signedIn || closing || page != "workflow" || api is not { Token: not null } service)
        {
            roomWorkflowTimer.Stop();
            return;
        }

        if (roomWorkflowView is null)
        {
            roomWorkflowView = BuildRoomWorkflow(service, null);
            roomWorkflowContent.Child = roomWorkflowView.Content;
        }
        roomWorkflowTimer.Tick -= OnRoomWorkflowTick;
        roomWorkflowTimer.Tick += OnRoomWorkflowTick;
        roomWorkflowTimer.Start();
        _ = roomWorkflowView.Refresh();
    }

    private void OnRoomWorkflowTick(object? sender, EventArgs args)
    {
        if (roomWorkflowView is { } view) _ = view.Refresh();
    }

    private void ClearRoomWorkflow()
    {
        roomWorkflowTimer.Stop();
        roomWorkflowTimer.Tick -= OnRoomWorkflowTick;
        roomWorkflowView = null;
        roomWorkflowContent.Child = null;
    }

    private void RefreshRoomWorkflowAppearance()
    {
        roomWorkflowHeading.Child = Heading("เครื่องมือห้อง", "จัดที่นั่ง รับไฟล์ และดูคิวขอความช่วยเหลือ");
        if (roomWorkflowView is not { } view || api is not { Token: not null } service) return;

        var draft = view.Snapshot();
        roomWorkflowView = BuildRoomWorkflow(service, draft);
        roomWorkflowContent.Child = roomWorkflowView.Content;
        UpdateRoomWorkflow();
    }

    private WorkflowView BuildRoomWorkflow(ClassroomApi service, WorkflowDraft? draft)
    {
        var credential = service.Token;
        var frame = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 8 };
        var surface = Box(theme.Surface, frame, 14, new Thickness(16), theme.Line);
        bool IsActive() => !closing && signedIn && page == "workflow" && service.Token == credential &&
            ReferenceEquals(roomWorkflowView?.Content, surface);
        var feedback = theme.Text("", 14, theme.Warn);
        var map = new RoomMapPanel(theme, draft?.Map, message => feedback.Text = message, ids =>
        {
            OpenPage("manage");
            managementPage?.SelectDevices(ids);
        },
            layout => service.Post<RoomMap>("api/teacher/workflow/map", layout, lifetime.Token),
            issue => service.Post<RoomMap>("api/teacher/workflow/seat-issue", issue, lifetime.Token), IsActive);
        var helpRows = Column(6);
        var fileRows = Column(6);
        HelpTicket[] help = [];
        FileCollection[] rounds = [];
        Guid? chosenRound = draft?.Round;
        Desk[] displayed = [];
        bool loading = false, changing = false;
        var collectionName = theme.Input("ชื่อรอบรับไฟล์", "กรอกชื่อรอบรับไฟล์");
        collectionName.MaxLength = 100;
        collectionName.Text = draft?.RoundName;
        var roundChoice = new ComboBox { MinWidth = 245 };
        bool settingRound = false;

        Button Action(string label, string icon, Func<Task> handler, bool primary = false)
        {
            var button = theme.Action(label, icon, primary);
            button.Click += async (_, _) =>
            {
                if (changing || !IsActive()) return;
                changing = true;
                feedback.Text = "";
                try { await handler(); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException
                    or UnauthorizedAccessException or System.Text.Json.JsonException)
                { feedback.Text = "ดำเนินการไม่สำเร็จ ตรวจการเชื่อมต่อหรือพื้นที่จัดเก็บแล้วลองอีกครั้ง"; }
                finally { changing = false; }
            };
            return button;
        }

        void RenderHelp()
        {
            helpRows.Children.Clear();
            if (help.Length == 0) helpRows.Children.Add(theme.Text("ยังไม่มีคำขอความช่วยเหลือ", 14, theme.Muted));
            foreach (var ticket in help)
            {
                var desk = displayed.FirstOrDefault(item => item.Id == ticket.Device && item.PairingId == ticket.Pairing);
                var actions = Row(7);
                if (desk?.Online == true)
                    actions.Children.Add(Action("เปิดจอ", "monitor", () => { OpenScreen(desk); return Task.CompletedTask; }));
                actions.Children.Add(Action("แก้เสร็จแล้ว", "check-circle", async () =>
                {
                    await service.Post($"api/teacher/workflow/help/{ticket.Id:D}", new { }, lifetime.Token);
                    help = help.Where(item => item.Id != ticket.Id).ToArray();
                    RenderHelp();
                }));
                helpRows.Children.Add(Box(theme.Soft, Column(5,
                    theme.Text(desk?.Name ?? ticket.Device.ToUpperInvariant(), 16, bold: true),
                    theme.Text($"ขอความช่วยเหลือ {ticket.Opened.ToLocalTime():HH:mm:ss} · รอ {(int)Math.Max(0, (DateTimeOffset.UtcNow - ticket.Opened).TotalMinutes)} นาที",
                        13, theme.Muted), actions), 10, new Thickness(10)));
            }
        }

        async Task SaveCollectionFile(FileCollection round, CollectionFile item)
        {
            if (!ManagementLimits.ValidFilename(item.Name) || !ManagementLimits.ValidFilename(item.Device)) return;
            var path = (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                { Title = "เลือกโฟลเดอร์เก็บไฟล์รับกลับ" })).FirstOrDefault()?.TryGetLocalPath();
            if (path is null || service.Token != credential || closing) return;
            var target = Directory.CreateDirectory(Path.Combine(path, $"SLC-{round.Id:N}", item.Device.ToUpperInvariant())).FullName;
            var temp = Path.Combine(target, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    await service.Download($"api/teacher/workflow/collections/{round.Id:D}/files/{item.Id:D}", stream, lifetime.Token);
                File.Move(temp, Path.Combine(target, item.Name), overwrite: false);
                feedback.Text = $"บันทึก {item.Name} ในโฟลเดอร์ {item.Device.ToUpperInvariant()} แล้ว";
            }
            finally { File.Delete(temp); }
        }

        void RenderFiles()
        {
            fileRows.Children.Clear();
            var round = rounds.FirstOrDefault(item => item.Id == chosenRound) ?? rounds.FirstOrDefault();
            if (round is null) { fileRows.Children.Add(theme.Text("ยังไม่มีรอบรับไฟล์", 14, theme.Muted)); return; }
            fileRows.Children.Add(theme.Text($"{(round.Closed ? "ปิดรอบ" : "กำลังรับไฟล์")} · ส่งแล้ว {round.Files.Length}/{round.Targets.Length} เครื่อง", 15, bold: true));
            if (!round.Closed)
                fileRows.Children.Add(Action("ปิดรอบนี้", "close-circle", async () =>
                {
                    await service.Post($"api/teacher/workflow/collections/{round.Id:D}/close", new { }, lifetime.Token);
                    rounds = rounds.Select(item => item.Id == round.Id ? item with { Closed = true } : item).ToArray();
                    RenderFiles();
                }));
            foreach (var target in round.Targets)
            {
                var file = round.Files.FirstOrDefault(item => item.Device == target.Device);
                var row = Column(4, theme.Text(target.Device.ToUpperInvariant(), 14, bold: true),
                    theme.Text(file is null ? "ยังไม่ส่ง" : $"{file.Name} · {file.Bytes / 1024d:N1} KiB", 13, theme.Muted));
                if (file is not null) row.Children.Add(Action("บันทึกไฟล์", "download-square", () => SaveCollectionFile(round, file)));
                fileRows.Children.Add(Box(theme.Soft, row, 9, new Thickness(8)));
            }
        }

        void SetRounds(FileCollection[] updated)
        {
            rounds = updated;
            if (chosenRound is null || !rounds.Any(item => item.Id == chosenRound)) chosenRound = rounds.FirstOrDefault()?.Id;
            settingRound = true;
            roundChoice.ItemsSource = rounds.Select(item => item.Title).ToArray();
            roundChoice.SelectedIndex = Array.FindIndex(rounds, item => item.Id == chosenRound);
            settingRound = false;
            RenderFiles();
        }

        async Task RefreshRoom()
        {
            if (loading || changing || !IsActive()) return;
            loading = true;
            try
            {
                var devicesTask = service.Get<Desk[]>("api/teacher/desks", lifetime.Token);
                var mapTask = service.Get<RoomMap>("api/teacher/workflow/map", lifetime.Token);
                var helpTask = service.Get<HelpTicket[]>("api/teacher/workflow/help", lifetime.Token);
                var filesTask = service.Get<FileCollection[]>("api/teacher/workflow/collections", lifetime.Token);
                await Task.WhenAll(devicesTask, mapTask, helpTask, filesTask);
                if (!IsActive() || changing) return;
                displayed = devicesTask.Result;
                map.Apply(mapTask.Result, displayed);
                help = helpTask.Result;
                RenderHelp();
                var nextRounds = filesTask.Result;
                if (!rounds.Select(item => (item.Id, item.Closed, item.Files.Length)).SequenceEqual(
                    nextRounds.Select(item => (item.Id, item.Closed, item.Files.Length)))) SetRounds(nextRounds);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            { if (IsActive()) feedback.Text = "อ่านข้อมูลห้องไม่ได้ ระบบจะลองใหม่"; }
            finally { loading = false; }
        }

        var openRound = Action("เปิดรอบรับไฟล์", "folder-with-files", async () =>
        {
            var title = (collectionName.Text ?? "").Trim();
            var targets = map.CollectionTargets();
            if (title.Length == 0 || targets.Length == 0) { feedback.Text = "กรอกชื่อรอบและเลือกเครื่องก่อน"; return; }
            if (rounds.Any(item => !item.Closed)) { feedback.Text = "ปิดรอบเดิมก่อนเปิดรอบใหม่"; return; }
            var round = await service.Post<FileCollection>("api/teacher/workflow/collections", new CollectionStart(title, targets), lifetime.Token);
            chosenRound = round.Id;
            SetRounds([round, .. rounds]);
            collectionName.Text = "";
            feedback.Text = $"เปิดรับไฟล์จาก {targets.Length} เครื่องแล้ว";
        }, true);
        roundChoice.SelectionChanged += (_, _) =>
        {
            if (!settingRound && roundChoice.SelectedIndex >= 0)
            { chosenRound = rounds[roundChoice.SelectedIndex].Id; RenderFiles(); }
        };
        var collections = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        Put(collections, Column(8, collectionName, openRound,
            theme.Text("ใช้เครื่องที่เลือกบนแผนผัง ถ้าไม่ได้เลือกจะใช้เครื่องพร้อมใช้ทั้งหมด", 13, theme.Muted),
            roundChoice), 0);
        Put(collections, new ScrollViewer { Content = fileRows }, 0, 1);
        var tab = new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "แผนผังห้อง", Content = map },
                new TabItem { Header = "คิวขอความช่วยเหลือ", Content = new ScrollViewer { Content = helpRows } },
                new TabItem { Header = "รับไฟล์กลับ", Content = collections }
            },
            SelectedIndex = draft?.Tab ?? 0
        };
        Put(frame, tab, 0);
        Put(frame, feedback, 0, 1);
        return new(surface, RefreshRoom, () => new WorkflowDraft(tab.SelectedIndex, map.Snapshot(), collectionName.Text, chosenRound));
    }
}