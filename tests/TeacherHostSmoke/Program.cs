using System.Net.Sockets;
using System.Text.Json;
using Classroom.Client;
using Classroom.Teacher;

if (args.Length is < 1 or > 2) throw new ArgumentException("Pass teacher.json and optionally --wait.");
var config = Config.Read([args[0]], "teacher.json");
using var api = new ClassroomApi(config.Origin, config.CertificateSha256);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using (var server = new TeacherServer())
{
    await server.Start(api, config.LocalHost ?? throw new InvalidDataException("Missing host config"), timeout.Token);
    var health = await api.Get<JsonElement>("health", timeout.Token);
    if (health.GetProperty("status").GetString() != "ready") throw new InvalidOperationException("HTTPS failed.");
    using var media = new TcpClient();
    await media.ConnectAsync("127.0.0.1", 8889, timeout.Token);
    Console.WriteLine("PASS teacher owns a ready HTTPS server and media router");
    if (args is [_, "--wait"])
    {
        _ = Console.ReadLine();
    }
}
for (int i = 0; i < 15; i++)
{
    using var check = new TcpClient();
    try
    {
        await check.ConnectAsync(api.Origin.Host, api.Origin.Port, timeout.Token);
    }
    catch (SocketException)
    {
        Console.WriteLine("PASS closing the teacher stops its local server");
        return;
    }
    await Task.Delay(150, timeout.Token);
}
throw new InvalidOperationException("The owned server is still running.");
