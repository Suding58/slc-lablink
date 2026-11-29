using System.Diagnostics;
using System.Text.Json;
using Classroom.Client;

if (args.Length is < 3 or > 4) throw new ArgumentException("Pass teacher configuration, test credentials, ffmpeg.exe, and optional duration.");
var duration = args.Length == 4 && int.TryParse(args[3], out int seconds) ? Math.Clamp(seconds, 2, 45) : 2;
var configuration = Config.Read([args[0]], "teacher.json");
using var credentials = JsonDocument.Parse(File.ReadAllText(args[1]));
var teacher = credentials.RootElement.GetProperty("teacher").Deserialize<Login>(Config.Json)!;
using var api = new ClassroomApi(configuration.Origin, configuration.CertificateSha256);
_ = await api.Get<JsonElement>("health");
using (var wrong = new ClassroomApi(configuration.Origin, new string('0', 64)))
{
    try
    {
        _ = await wrong.Get<JsonElement>("health");
        throw new InvalidOperationException("The invalid certificate pin was accepted.");
    }
    catch (HttpRequestException) { }
}
api.Token = (await api.Post<TeacherToken>("api/teacher/login", teacher)).Token;
var plan = new ViewPlan([], null, false, true);
await api.Post("api/teacher/plan", plan);
using var stopLease = new CancellationTokenSource();
var keepLease = RefreshPlan(api, plan, stopLease.Token);
try
{
    var ticket = await api.Post<MediaTicket>("api/media/ticket", new MediaRequest("teacher", "publish"));
    using var relay = new WhipRelay(api.Origin, ticket, configuration.CertificateSha256);
    var info = new ProcessStartInfo(args[2])
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
    };
    foreach (string argument in new[] { "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi",
        "-i", "testsrc2=size=320x180:rate=8", "-t", duration.ToString(System.Globalization.CultureInfo.InvariantCulture), "-an", "-c:v", "libx264", "-threads", "2",
        "-pix_fmt", "yuv420p", "-profile:v", "baseline", "-preset", "ultrafast", "-tune", "zerolatency",
        "-bf", "0", "-g", "8", "-progress", "pipe:1", "-f", "whip", relay.Address.AbsoluteUri })
        info.ArgumentList.Add(argument);
    using var ffmpeg = Process.Start(info) ?? throw new InvalidOperationException("Could not launch FFmpeg.");
    var output = ffmpeg.StandardOutput.ReadToEndAsync();
    var error = ffmpeg.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(duration + 13));
    try { await ffmpeg.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) { ffmpeg.Kill(); throw; }
    if (ffmpeg.ExitCode != 0 || !(await output).Contains("progress=end"))
        throw new InvalidOperationException((await error).Replace(ticket.Token, "[credential]", StringComparison.Ordinal));
}
finally
{
    await stopLease.CancelAsync();
    await keepLease;
    await api.Post("api/teacher/plan", new ViewPlan([], null, false, false));
}
Console.WriteLine("PASS verified host-only HTTPS, rejected the wrong certificate pin, and published test video over WHIP");

static async Task RefreshPlan(ClassroomApi api, ViewPlan plan, CancellationToken stop)
{
    using var interval = new PeriodicTimer(TimeSpan.FromSeconds(2));
    try
    {
        while (await interval.WaitForNextTickAsync(stop))
            await api.Post("api/teacher/plan", plan, stop);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}
