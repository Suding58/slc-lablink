using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Classroom.Client;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Classroom.Student;

internal sealed class StationTools(ClassroomApi api, string storage, Action<string> notify, Action policyChanged,
    Action<bool> audioChanged, Func<string> allowGuest, Func<string> signOut, Guid windowsSessionInstance,
    Func<bool> canShowDesktop) : IDisposable
{
    private volatile AccessSettings settings = AccessSettings.Open;
    private readonly WindowsWebPolicy nativeWeb = new();
    private readonly BrowserPolicyRefresh browserRefresh = new();
    private bool serviceWebPolicy;
    private readonly OutputAudio audio = new(api, audioChanged);
    private readonly StudentFiles files = new(Path.Combine(storage, "received"));
    private readonly DesktopWallpaper wallpaper = new(storage);
    private readonly InstalledPrograms programs = new();
    private bool busy;
    private static readonly string Updater = Path.Combine(AppContext.BaseDirectory, ProductIdentity.StationUpdater + ".exe");
    private static readonly RuntimeJournal UpdateJournal = new("Student", "updater");
    internal static bool CanUpdate => File.Exists(Updater);
    private int generation;
    private TaskReport? pendingReport;
    private readonly string webLeasePath = Path.Combine(storage, "web-lease.json");
    private WebPolicyLease? webLease = PolicyLeaseFile.Read<WebPolicyLease>(Path.Combine(storage, "web-lease.json"));

    private void SetWebLease(WebPolicyLease? value)
    {
        if (value == webLease) return;
        webLease = value;
        try { PolicyLeaseFile.Save(webLeasePath, value); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public string Inbox { get; } = Path.Combine(storage, "received");
    public AccessSettings Access => settings;
    public string? WebRevision => nativeWeb.Revision;
    public string? AppPolicyRevision { get; private set; }
    public bool NativeWebFailed => nativeWeb.Failed;
    public bool NativeWebPrepared => nativeWeb.Prepared;
    public WebPolicyIssue? NativeWebIssue => nativeWeb.Issue;
    public bool AllowsApp(string name) => settings.AllowsApp(name);

    private bool refreshRequested;
    private long policyRead;

    // A file transfer or program inventory can hold the general command queue.
    // Read the web-only snapshot without taking another task from that queue.
    private async Task RefreshWeb(CancellationToken stop)
    {
        var read = ++policyRead;
        var current = generation;
        try
        {
            var snapshot = await api.Get<FirewallPolicyLease>("api/station/firewall/lease", stop);
            if (stop.IsCancellationRequested || current != generation || read != policyRead ||
                snapshot.BrowserSettings is not { } web || !web.Valid()) return;
            SetWebLease(snapshot.Expires is { } expiry && snapshot.BrowserRestore is { } restore && restore.Valid()
                ? new WebPolicyLease(expiry, restore) : null);
            Apply(settings.ChangeWeb(web) with { WebEnabled = web.WebEnabled });
            ExpireWebLease();
            if (!serviceWebPolicy) nativeWeb.Apply(settings);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException
            or System.Text.Json.JsonException) { /* The queued refresh retries after the current command. */ }
    }

    public async Task Refresh(bool desktopLocked, CancellationToken stop, bool expedited = false)
    {
        if (desktopLocked) return;
        if (busy)
        {
            refreshRequested |= expedited;
            if (expedited) await RefreshWeb(stop);
            return;
        }
        busy = true;
        var requestGeneration = generation;
        try
        {
            if (pendingReport is { } old)
            {
                try { await api.Post("api/station/tools/report", old, stop); }
                catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.BadRequest) { }
                pendingReport = null;
            }

            var read = ++policyRead;
            var response = await api.Get<StationManagement>("api/station/tools", stop);
            if (stop.IsCancellationRequested || generation != requestGeneration) return;
            serviceWebPolicy = response.ServiceWebPolicy;
            if (read == policyRead && response.Settings.Valid())
            {
                SetWebLease(response.WebLease);
                Apply(response.Settings);
                ExpireWebLease();
                AppPolicyRevision ??= settings.ApplicationRevision();
            }
            if (!serviceWebPolicy) nativeWeb.Apply(settings);
            var writtenRevision = serviceWebPolicy ? response.ServiceBrowserWrittenRevision : nativeWeb.Failed ? null : nativeWeb.Revision;
            await browserRefresh.Observe(writtenRevision, settings, stop);
            audio.Set(response.Listen);
            foreach (var task in response.Tasks)
            {
                pendingReport = await Run(task, stop);
                if (pendingReport is null) continue;
                await api.Post("api/station/tools/report", pendingReport, stop);
                pendingReport = null;
            }
            if (response.WebLogRequest is { } webLog)
            {
                var report = await Task.Run(() => WebLogReader.Read(webLog, WebLogSource.Browser, WebLogWriter.StudentApp), stop);
                try { await api.Post("api/station/tools/web-log", report, stop); }
                catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) { }
            }
            if (response.InventoryRequested)
                await api.Post("api/station/tools/inventory", new StationInventory(files.Available(), programs.Refresh()), stop);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            audio.Set(false);
        }
        finally
        {
            busy = false;
            if (refreshRequested)
            {
                refreshRequested = false;
                if (!stop.IsCancellationRequested && generation == requestGeneration) _ = Refresh(desktopLocked, stop);
            }
        }
    }

    public void Suspend(bool clearPolicies)
    {
        generation++;
        audio.Set(false);
        if (!clearPolicies) return;
        SetWebLease(null);
        Apply(AccessSettings.Open);
        AppPolicyRevision = null;
        if (!serviceWebPolicy) nativeWeb.Dispose();
    }

    public void ExpireWebLease()
    {
        if (webLease is not { } lease || lease.Expires > DateTimeOffset.UtcNow) return;
        SetWebLease(null);
        Apply(settings.ChangeWeb(lease.Restore) with { WebEnabled = lease.Restore.WebEnabled });
        if (!serviceWebPolicy) nativeWeb.Apply(settings);
    }

    private void Apply(AccessSettings policy)
    {
        var previous = settings;
        var webChanged = previous.Web != policy.Web || !previous.WebList(previous.Web).SequenceEqual(policy.WebList(policy.Web));
        var appsChanged = previous.Apps != policy.Apps || !previous.AppList(previous.Apps).SequenceEqual(policy.AppList(policy.Apps));
        if (!webChanged && !appsChanged) return;
        if (appsChanged) AppPolicyRevision = null;
        settings = policy;
        policyChanged();
    }

    private async Task<TaskReport?> Run(DeviceTask task, CancellationToken stop)
    {
        try
        {
            if (DeviceTask.ManagesWindowsSession(task.Kind))
            {
                if (task.WindowsSessionInstance != windowsSessionInstance)
                    throw new InvalidOperationException("เซสชัน Windows เปลี่ยนหรือปิดไปแล้ว");
                stop.ThrowIfCancellationRequested();
                return new TaskReport(task.Id, true, WindowsStudentSession.Execute(task.Kind));
            }
            if (task.Kind == DeviceAction.UpdateProgram)
            {
                if (!LanRelease.IsThreePartVersion(task.Text) || api.Origin.Scheme != "https" || !CanUpdate)
                    throw new InvalidOperationException("เครื่องนี้ยังไม่พร้อมอัปเดตผ่าน LAN");
                using var account = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(account).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("โปรแกรมผู้ใช้เปิดด้วยสิทธิ์ผู้ดูแล กรุณาปิดแล้วเปิดใหม่แบบปกติก่อนอัปเดตผ่าน LAN");
                var temporaryDirectory = Path.GetTempPath();
                var worker = Path.Combine(temporaryDirectory, ProductIdentity.StationUpdater + " Worker.exe");
                File.Copy(Updater, worker, overwrite: true);
                var launch = new ProcessStartInfo(worker)
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temporaryDirectory
                };
                launch.ArgumentList.Add(task.Id.ToString("D"));
                launch.ArgumentList.Add(task.Text!);
                using var process = Process.Start(launch) ?? throw new InvalidOperationException("เปิดตัวช่วยอัปเดตไม่สำเร็จ");
                return null;
            }
            if (task.Kind is DeviceAction.CloseOpenApps or DeviceAction.ForceCloseOpenApps or DeviceAction.ShowDesktop)
            {
                if (!InteractiveDesktop.IsAvailable())
                    throw new InvalidOperationException("Windows พักการเข้าถึงเดสก์ท็อป");
                if (task.Kind == DeviceAction.ShowDesktop)
                {
                    if (!canShowDesktop())
                        throw new InvalidOperationException("แสดงเดสก์ท็อปไม่ได้ขณะล็อกจอ รับชมเต็มจอ หรือรอเข้าสู่ระบบ");
                    return new TaskReport(task.Id, true, InteractiveDesktop.Show());
                }
                var (closed, forced, remaining) = await OpenApplicationWindows.Close(task.Kind == DeviceAction.ForceCloseOpenApps, stop);
                var message = $"ปิดแล้ว {closed} โปรแกรม" + (forced > 0 ? $" · สั่งบังคับปิด {forced}" : "");
                if (remaining.Length > 0)
                    message += " · ยังเปิดอยู่: " + string.Join(", ", remaining);
                else if (closed == 0) message = "ไม่มีหน้าต่างโปรแกรมที่เปิดอยู่";
                return new TaskReport(task.Id, remaining.Length == 0, message.Length > 180 ? message[..177] + "..." : message);
            }
            var detail = task.Kind switch
            {
                DeviceAction.ReceiveFile => await Receive(task, stop),
                DeviceAction.SetWallpaper => await SetWallpaper(task, stop),
                DeviceAction.OpenWeb => OpenWebsite(task.Text),
                DeviceAction.OpenApp => OpenApp(task.Text),
                DeviceAction.SetVolume or DeviceAction.AdjustVolume or DeviceAction.SetMute => Volume(task),

                DeviceAction.AllowGuest => allowGuest(),
                DeviceAction.SignOut => signOut(),
                _ => throw new InvalidOperationException("ไม่รองรับคำสั่งนี้")
            };
            return new TaskReport(task.Id, true, detail);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException or
            Win32Exception or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or
            HttpRequestException or OperationCanceledException)
        {
            if (task.Kind == DeviceAction.UpdateProgram)
            {
                UpdateJournal.Write("lan_update_launch_failed", error: error, reason: error.Message);
                var launchDetail = error switch
                {
                    Win32Exception { NativeErrorCode: 740 } => "Windows กำหนดให้ตัวช่วยอัปเดตขอสิทธิ์ผู้ดูแล กรุณาซ่อมแซมการติดตั้งที่เครื่องนี้",
                    UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 } =>
                        "บัญชี Windows ไม่มีสิทธิ์สร้างหรือเปิดตัวช่วยอัปเดตในโฟลเดอร์ชั่วคราว",
                    IOException when (error.HResult & 0xffff) is 32 or 33 => "ตัวช่วยอัปเดตกำลังถูกใช้งาน ลองสั่งใหม่เมื่อคำสั่งเดิมเสร็จ",
                    IOException when (error.HResult & 0xffff) is 39 or 112 => "พื้นที่ไม่พอสำหรับสร้างตัวช่วยอัปเดต",
                    InvalidOperationException => error.Message,
                    _ => "เตรียมตัวช่วยอัปเดตไม่สำเร็จ ตรวจบันทึกอัปเดตที่เครื่องผู้ใช้"
                };
                return new TaskReport(task.Id, false, launchDetail);
            }
            var detail = error switch
            {
                InvalidOperationException => error.Message,
                IOException when task.Kind == DeviceAction.ReceiveFile && (error.HResult & 0xffff) is 39 or 112 =>
                    "พื้นที่ว่างในโฟลเดอร์ปลายทางไม่พอสำหรับรับไฟล์",
                _ => "Windows หรือการเชื่อมต่อไม่พร้อมสำหรับคำสั่งนี้"
            };
            return new TaskReport(task.Id, false, detail.Length > 180 ? detail[..180] : detail);
        }
    }

    private string OpenWebsite(string? value)
    {
        var uri = AccessSettings.WebUri(value) ?? throw new InvalidOperationException("ลิงก์ต้องเป็น HTTP หรือ HTTPS");
        if (!settings.AllowsWeb(uri)) throw new InvalidOperationException("ลิงก์นี้ถูกจำกัดตามกฎเว็บของเครื่อง");
        using var launched = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return "ส่งลิงก์ให้เบราว์เซอร์แล้ว";
    }

    private string OpenApp(string? id)
    {
        programs.Open(id, settings);
        return "ส่งคำสั่งเปิดโปรแกรมแล้ว";
    }

    private static string Volume(DeviceTask task)
    {
        using var devices = new MMDeviceEnumerator();
        using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var volume = output.AudioEndpointVolume;
        if (task.Kind == DeviceAction.SetMute) volume.Mute = task.Value == 1;
        else if (task.Value is { } value)
            volume.MasterVolumeLevelScalar = task.Kind == DeviceAction.SetVolume ? value / 100f :
                Math.Clamp(volume.MasterVolumeLevelScalar + value / 100f, 0, 1);
        return volume.Mute ? "ปิดเสียงแล้ว" : $"ระดับเสียง {volume.MasterVolumeLevelScalar:P0}";
    }

    internal static int? OutputVolume()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return Math.Clamp((int)Math.Round(output.AudioEndpointVolume.MasterVolumeLevelScalar * 100), 0, 100);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or NAudio.MmException)
        {
            return null;
        }
    }

    private async Task<string> Receive(DeviceTask task, CancellationToken stop)
    {
        if (!ManagementLimits.ValidFilename(task.Text) || task.TransferBytes() is not > 0)
            throw new InvalidOperationException("ชื่อไฟล์หรือขนาดไฟล์ไม่ถูกต้อง");
        var target = task.Destination ?? new FileDestination(DeliveryRoot.Inbox);
        var folder = files.Resolve(target);
        if (task.TransferBytes() > ManagementLimits.FreeTransferBytes(folder))
            throw new InvalidOperationException("พื้นที่ว่างในโฟลเดอร์ปลายทางไม่พอสำหรับรับไฟล์");
        var temp = Path.Combine(folder, $".{task.Id:N}.part");
        var destination = Path.Combine(folder, task.Text!);
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await DownloadFile(task, stream, stop);
            }
            if (!string.Equals(files.Resolve(target), folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ปลายทางเปลี่ยนระหว่างการรับไฟล์");
            if (File.Exists(destination)) destination = Path.Combine(folder, $"{task.Id:N}"[..8] + " " + task.Text);
            File.Move(temp, destination);
            notify($"ได้รับไฟล์จากผู้ดูแล · {task.Text}");
            var message = "บันทึกไฟล์ที่ " + destination;
            return message.Length <= 180 ? message : message[..177] + "...";
        }
        finally { File.Delete(temp); }
    }

    private async Task<string> SetWallpaper(DeviceTask task, CancellationToken stop)
    {
        if (!ManagementLimits.ValidWallpaper(task.Text) || task.Value is not (> 0 and <= ManagementLimits.MaxFileBytes))
            throw new InvalidOperationException("รูปพื้นหลังต้องเป็น JPG, PNG หรือ BMP และมีขนาดไม่เกิน 10 MB");
        using var download = new MemoryStream(task.Value.Value);
        await DownloadFile(task, download, stop);
        download.Position = 0;
        await wallpaper.Set(download, stop);
        return "ตั้งพื้นหลัง Desktop แล้ว";
    }

    private async Task DownloadFile(DeviceTask task, Stream output, CancellationToken stop)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var expected = task.TransferBytes() ?? throw new InvalidOperationException("ไม่พบขนาดไฟล์");
        transfer.CancelAfter(task.Kind == DeviceAction.ReceiveFile ? ManagementLimits.TransferTimeout(expected) : TimeSpan.FromSeconds(30));
        await api.Download($"api/station/tools/files/{task.Id:D}", output, transfer.Token);
        if (output.Length != expected) throw new InvalidOperationException("ได้รับไฟล์ไม่ครบ");
    }

    public void Dispose() => Dispose(clearWebPolicy: true);

    internal void Dispose(bool clearWebPolicy)
    {
        if (clearWebPolicy && !serviceWebPolicy) nativeWeb.Dispose();
        audio.Dispose();
    }
}

internal sealed class OutputAudio(ClassroomApi api, Action<bool> changed) : IDisposable
{
    private readonly MemoryStream buffer = new();
    private WasapiLoopbackCapture? capture;
    private CancellationTokenSource? lifetime;
    private int rate;
    private int channels;
    public bool Active => capture is not null;

    public void Set(bool enabled)
    {
        if (enabled == Active) return;
        if (!enabled)
        {
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            var current = capture;
            capture = null;
            if (current is not null)
            {
                current.DataAvailable -= Read;
                current.Dispose();
            }
            lock (buffer) buffer.SetLength(0);
            changed(false);
            return;
        }
        try
        {
            var current = new WasapiLoopbackCapture();
            capture = current;
            rate = current.WaveFormat.SampleRate;
            channels = Math.Min(current.WaveFormat.Channels, 2);
            current.DataAvailable += Read;
            current.StartRecording();
            changed(true);
            lifetime = new CancellationTokenSource();
            _ = Send(lifetime.Token);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            Set(false);
        }
    }

    private void Read(object? sender, WaveInEventArgs args)
    {
        if (sender is not WasapiLoopbackCapture current) return;
        var format = current.WaveFormat is WaveFormatExtensible extended ? extended.ToStandardWaveFormat() : current.WaveFormat;
        int bytes = format.BitsPerSample / 8;
        if (bytes is < 2 or > 4 || format.BlockAlign <= 0) return;
        lock (buffer)
        {
            if (!ReferenceEquals(current, capture) || buffer.Length > 280000) return;
            Span<byte> sample = stackalloc byte[2];
            for (int i = 0; i + format.BlockAlign <= args.BytesRecorded; i += format.BlockAlign)
                for (int channel = 0; channel < channels; channel++)
                {
                    var raw = args.Buffer.AsSpan(i + channel * bytes, bytes);
                    int value = bytes switch
                    {
                        2 => BinaryPrimitives.ReadInt16LittleEndian(raw),
                        3 => (short)(raw[1] | raw[2] << 8),
                        _ when format.Encoding == WaveFormatEncoding.IeeeFloat =>
                            (short)(Math.Clamp(BitConverter.ToSingle(raw), -1, 1) * short.MaxValue),
                        _ => BinaryPrimitives.ReadInt32LittleEndian(raw) >> 16
                    };
                    BinaryPrimitives.WriteInt16LittleEndian(sample, (short)value);
                    buffer.Write(sample);
                }
        }
    }

    private async Task Send(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                byte[] chunk;
                lock (buffer)
                {
                    chunk = buffer.ToArray();
                    buffer.SetLength(0);
                }
                if (chunk.Length is > 0 and <= 380000)
                    await api.Post("api/station/tools/audio", new AudioFrame(0, rate, channels, chunk), stop);
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (!stop.IsCancellationRequested) Set(false);
        }
    }

    public void Dispose()
    {
        Set(false);
        buffer.Dispose();
    }
}
