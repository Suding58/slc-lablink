using Classroom.Client;

namespace Classroom.UpdateService;

// All source and target paths are chosen locally by the service. No client
// path, command line, registry value or URL is accepted over the pipe.
internal sealed class MachineUpdate(string root, string firewallRoot, Action<string> stop, Action<string> start)
{
    private readonly (string Name, string Service, string Directory)[] components =
    [
        (StationPackage.Filter, StationPackage.FilterService, firewallRoot),
        (StationPackage.ServiceExe, StationPackage.Service, root)
    ];

    internal void Commit(Version installed)
    {
        var pending = Path.Combine(root, "pending");
        var manifest = StationPackage.Verify(StationPackage.ReadInventory(Path.Combine(pending, StationPackage.Inventory)),
            File.ReadAllBytes(Path.Combine(root, StationPackage.Key)));
        if (Version.Parse(manifest.Build) <= installed) throw new InvalidDataException("Stale build");
        foreach (var item in components)
        {
            var target = Path.Combine(item.Directory, item.Name);
            if (!File.Exists(target) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(item.Directory).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Unexpected installed component");
            using var input = File.OpenRead(Path.Combine(pending, item.Name));
            manifest.CheckFile(item.Name, input);
        }

        var stopped = new List<string>();
        var changed = new Stack<(string Target, string Backup)>();
        try
        {
            foreach (var item in components.Reverse())
            {
                stop(item.Service);
                stopped.Add(item.Service);
            }
            foreach (var item in components)
            {
                var target = Path.Combine(item.Directory, item.Name);
                var backup = Path.Combine(root, item.Name + ".previous");
                File.Delete(backup);
                File.Replace(Path.Combine(pending, item.Name), target, backup);
                changed.Push((target, backup));
            }
            foreach (var item in components) start(item.Service);
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            void Attempt(Action action)
            {
                try { action(); }
                catch (Exception error) { errors.Add(error); }
            }
            foreach (var service in stopped) Attempt(() => stop(service));
            foreach (var (target, backup) in changed) Attempt(() => File.Replace(backup, target, null));
            foreach (var service in stopped.AsEnumerable().Reverse()) Attempt(() => start(service));
            if (errors.Count > 1) throw new AggregateException("Rollback incomplete", errors);
            throw;
        }
        foreach (var (_, backup) in changed)
            try { File.Delete(backup); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
