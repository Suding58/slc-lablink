using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private enum BroadcastAction { Cancel, Freeze, Resume, StopSelected, StopAll }
    private sealed record BroadcastSnapshot(Guid Id, byte[] Image);
    private sealed record BroadcastAudience(Control View, TextBlock Hint, Func<string[]?> ReadTargets);
    private readonly Dictionary<string, BroadcastSnapshot> broadcastSnapshots = new(StringComparer.Ordinal);
    private string[]? broadcastTargets;
    private int broadcastRevision;
    private bool managingBroadcast;
    private bool broadcastControlsOpen;
    private bool ReceivesBroadcast(string device) => broadcast &&
        (broadcastTargets is null || broadcastTargets.Contains(device));
    private bool BroadcastLives => broadcast && (broadcastTargets is null && desks.Length == 0 ||
        (broadcastTargets ?? desks.Select(desk => desk.Id).ToArray()).Any(id => !broadcastSnapshots.ContainsKey(id)));

    private async void OnBroadcast(object? sender, RoutedEventArgs e)
    {
        if (managingBroadcast || api is not { Token: { } credential } service) return;
        managingBroadcast = true;
        try
        {
            if (!broadcast)
            {
                if (!await SelectScreen() || credential != service.Token) return;
                broadcast = true;
            }
            else
            {
                // Stop capturing before the controls can appear in a shared desktop.
                broadcastControlsOpen = true;
                broadcastRevision++;
                publisher?.Stop();
                StopBroadcastFallback();
                var (action, targets) = await BroadcastControls();
                if (closing || credential != service.Token) return;
                switch (action)
                {
                    case BroadcastAction.StopAll:
                        ResetBroadcast();
                        break;
                    case BroadcastAction.StopSelected:
                        broadcastTargets = (broadcastTargets ?? desks.Select(desk => desk.Id)).Except(targets).ToArray();
                        foreach (var id in targets) broadcastSnapshots.Remove(id);
                        if (broadcastTargets.Length == 0) ResetBroadcast();
                        break;
                    case BroadcastAction.Freeze:
                        if (broadcastSource.Problem is { } problem)
                        {
                            ShowFeedback(problem);
                            return;
                        }
                        var snapshot = await TakeBroadcastSnapshot(service);
                        if (closing || credential != service.Token) return;
                        if (broadcastTargets is not null) broadcastTargets = broadcastTargets.Union(targets).ToArray();
                        foreach (var id in targets) broadcastSnapshots[id] = snapshot;
                        if (!BroadcastLives) StopBroadcastFallback();
                        break;
                    case BroadcastAction.Resume:
                        if (broadcastTargets is not null) broadcastTargets = broadcastTargets.Union(targets).ToArray();
                        foreach (var id in targets) broadcastSnapshots.Remove(id);
                        break;
                    default:
                        return;
                }
            }
            broadcastRevision++;
            UpdateBroadcastButton();
            if (!broadcastControlsOpen) await Refresh();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
            System.ComponentModel.Win32Exception or System.IO.IOException or InvalidOperationException)
        {
            if (!closing) ShowFeedback(error is OperationCanceledException ? "จับภาพไม่ทัน กรุณาลองอีกครั้ง" : Friendly(error));
        }
        finally
        {
            managingBroadcast = false;
            if (broadcastControlsOpen)
            {
                broadcastControlsOpen = false;
                broadcastRevision++;
                if (!closing && credential == service.Token) await Refresh();
            }
        }
    }

    private void ResetBroadcast()
    {
        broadcast = false;
        compatibilityFrames = null;
        broadcastSnapshots.Clear();
        broadcastTargets = null;
        broadcastLine = null;
        broadcastRevision++;
        publisher?.Stop();
        StopBroadcastFallback();
        UpdateStrip();
    }

    private async Task<BroadcastSnapshot> TakeBroadcastSnapshot(ClassroomApi service)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await foreach (var image in compatibilityFrames?.Backup(timeout.Token) ??
            JpegScreenCapture.Read(captureExecutable, broadcastSource.Handle, timeout.Token))
        {
            var snapshot = new BroadcastSnapshot(Guid.NewGuid(), image);
            await service.PostImage($"api/teacher/broadcast-snapshot/{snapshot.Id}", image, timeout.Token);
            return snapshot;
        }
        throw new InvalidOperationException("จับภาพจากแหล่งที่เลือกไม่ได้ ตรวจว่าหน้าต่างต้นทางยังเปิดอยู่");
    }

    private async Task SendViewPlan(ClassroomApi service, ViewPlan plan, BroadcastSnapshot[] snapshots, int revision)
    {
        try { await service.Post("api/teacher/plan", plan, lifetime.Token); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict && snapshots.Length > 0 &&
            revision == broadcastRevision)
        {
            await Task.WhenAll(snapshots.Select(snapshot =>
                service.PostImage($"api/teacher/broadcast-snapshot/{snapshot.Id}", snapshot.Image, lifetime.Token)));
            if (revision == broadcastRevision)
                await service.Post("api/teacher/plan", plan, lifetime.Token);
        }
    }

    private BroadcastAudience CreateBroadcastAudience(string[]? selected)
    {
        var all = new CheckBox { Content = "ทุกเครื่อง", IsChecked = selected is null };
        var hint = theme.Text("เลือกเฉพาะเครื่องที่จะรับชม", 13, theme.Muted);
        var items = Column(2);
        var choices = SortOverview(desks).Select(desk =>
        {
            var status = desk.Online ? "ออนไลน์" : "ออฟไลน์";
            var checkbox = new CheckBox
            {
                Content = Row(8, DeviceMark(desk.Online), theme.Text($"{desk.Name} · {status}", 14)),
                IsChecked = selected?.Contains(desk.Id) ?? broadcast
            };
            items.Children.Add(checkbox);
            return (desk.Id, Checkbox: checkbox);
        }).ToArray();
        if (choices.Length == 0) items.Children.Add(theme.Text("ยังไม่มีเครื่องที่จับคู่", 13, theme.Muted));
        var list = new ScrollViewer { Content = items, MaxHeight = 154, IsVisible = all.IsChecked != true };
        all.IsCheckedChanged += (_, _) => list.IsVisible = all.IsChecked != true;
        var view = theme.GlassCard(Column(5, theme.Text("เครื่องที่จะรับชม", 17, bold: true), all, list, hint),
            13, new Thickness(12));
        return new(view, hint, () => all.IsChecked == true ? null :
            choices.Where(choice => choice.Checkbox.IsChecked == true).Select(choice => choice.Id).ToArray());
    }

    private async Task<(BroadcastAction Action, string[] Targets)> BroadcastControls()
    {
        var labels = Column(3);
        var choices = SortOverview(desks).Select(desk =>
        {
            var state = !ReceivesBroadcast(desk.Id) ? "ไม่ได้แชร์" :
                broadcastSnapshots.ContainsKey(desk.Id) ? "ภาพค้าง" : "ส่งสด";
            var checkbox = new CheckBox
            {
                Content = Row(8, DeviceMark(desk.Online), theme.Text($"{desk.Name} · {state}", 15)),
                IsChecked = desk.Id == overviewSelected
            };
            labels.Children.Add(checkbox);
            return (desk.Id, CheckBox: checkbox);
        }).ToArray();
        if (choices.Length == 0) labels.Children.Add(theme.Text("ยังไม่มีเครื่องที่จับคู่", 14, theme.Muted));
        var selection = theme.Text("", 13, theme.Muted);
        var selectAll = theme.Action("เลือกทุกเครื่อง", "check-circle");
        var clear = theme.Action("ล้างตัวเลือก", "close-circle");
        var freeze = theme.Action("ค้างหรืออัปเดตภาพที่เลือก", "clock-circle");
        var resume = theme.Action("ส่งสดให้เครื่องที่เลือก", "screen-share", true);
        var stop = theme.Action("หยุดแชร์เครื่องที่เลือก", "close-circle");
        var stopAll = theme.Action("หยุดแชร์ทั้งหมด", "close-circle");
        var cancel = theme.Action("ปิด", "close-circle");
        string[] Selected() => choices.Where(choice => choice.CheckBox.IsChecked == true).Select(choice => choice.Id).ToArray();
        void UpdateSelection()
        {
            var selected = Selected();
            freeze.IsEnabled = resume.IsEnabled = clear.IsEnabled = selected.Length > 0;
            stop.IsEnabled = selected.Any(ReceivesBroadcast);
            selectAll.IsEnabled = choices.Length > selected.Length;
            selection.Text = $"เลือก {selected.Length} จาก {choices.Length} เครื่อง";
        }
        foreach (var item in choices) item.CheckBox.IsCheckedChanged += (_, _) => UpdateSelection();
        selectAll.Click += (_, _) => { foreach (var item in choices) item.CheckBox.IsChecked = true; };
        clear.Click += (_, _) => { foreach (var item in choices) item.CheckBox.IsChecked = false; };
        UpdateSelection();
        var actions = Row(8, cancel, stopAll);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = Dialog("จัดการการแชร์จอ", Column(12,
            Row(10, IconFor("screen-share", 27), theme.Text("จัดการการแชร์จอ", 25, bold: true)),
            theme.GlassCard(Column(7, Row(8, selectAll, clear, selection),
                new ScrollViewer { Content = labels, MaxHeight = 245 }), 13, new Thickness(12)),
            Row(8, freeze, resume, stop), actions));
        dialog.Width = 680;
        freeze.Click += (_, _) => dialog.Close(BroadcastAction.Freeze);
        resume.Click += (_, _) => dialog.Close(BroadcastAction.Resume);
        stop.Click += (_, _) => dialog.Close(BroadcastAction.StopSelected);
        stopAll.Click += (_, _) => dialog.Close(BroadcastAction.StopAll);
        cancel.Click += (_, _) => dialog.Close(BroadcastAction.Cancel);
        return (await dialog.ShowDialog<BroadcastAction>(this), Selected());
    }
}
