using System.Text.Json;

namespace Classroom.Client;

public sealed class RuntimeJournal(string role, string stream = "application")
{
    private readonly object gate = new();
    private static readonly string AppVersion = ProductIdentity.DisplayVersion(typeof(RuntimeJournal).Assembly);

    public string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ProductIdentity.Name, "Logs", role);

    private string StateFolder => Path.Combine(Folder, "state");
    private string Marker(int processId) => Path.Combine(StateFolder, $"runtime-{processId}.active");

    public void Write(string kind, int? processId = null, int? exitCode = null, Exception? error = null, string? reason = null)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, stream + ".jsonl");
                if (File.Exists(file) && new FileInfo(file).Length >= 512 * 1024)
                    File.Move(file, file + ".old", overwrite: true);
                var entry = new { time = DateTimeOffset.Now, @event = kind, version = AppVersion,
                    pid = processId ?? Environment.ProcessId, exitCode, error = error?.GetType().FullName,
                    hresult = error?.HResult, reason };
                File.AppendAllText(file, JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    public Session Begin()
    {
        var marker = Marker(Environment.ProcessId);
        FileStream? active = null;
        var interrupted = false;
        try
        {
            Directory.CreateDirectory(StateFolder);
            foreach (var previous in Directory.EnumerateFiles(StateFolder, "runtime-*.active"))
            {
                var name = Path.GetFileNameWithoutExtension(previous);
                if (int.TryParse(name.AsSpan("runtime-".Length), out int pid) && pid > 0 && ForgetRun(pid))
                {
                    interrupted = true;
                    Write("previous_run_interrupted", pid);
                }
            }
            active = new FileStream(marker, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Write("session_tracking_error", error: error);
        }
        Write("started");
        return new Session(this, marker, active, interrupted);
    }

    public bool ForgetRun(int processId)
    {
        try
        {
            var marker = Marker(processId);
            using var abandon = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
            File.Delete(marker);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public sealed class Session : IDisposable
    {
        private readonly RuntimeJournal journal;
        private readonly string marker;
        private readonly FileStream? active;
        private readonly UnhandledExceptionEventHandler unhandled;

        internal Session(RuntimeJournal journal, string marker, FileStream? active, bool interrupted)
        {
            this.journal = journal;
            this.marker = marker;
            this.active = active;
            Interrupted = interrupted;
            unhandled = (_, args) => journal.Write("unhandled_error", error: args.ExceptionObject as Exception);
            AppDomain.CurrentDomain.UnhandledException += unhandled;
        }

        public int ExitCode { get; set; }
        public bool Interrupted { get; }

        public void Dispose()
        {
            AppDomain.CurrentDomain.UnhandledException -= unhandled;
            journal.Write("exited", exitCode: ExitCode);
            if (active is null) return;
            try { File.Delete(marker); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { active.Dispose(); }
        }
    }
}
