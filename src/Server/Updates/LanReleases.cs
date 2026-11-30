using System.Net;
using System.Text.Json;
using Classroom.Client;

namespace Classroom.Server;

internal static class LanReleases
{
    public static IResult Serve(string role, string? requestedVersion, HttpContext context)
    {
        var connection = context.Connection;
        if (role is not ("teacher" or "student")) return Results.NotFound();
        if (role == "student" && !context.User.IsInRole("device")) return Results.Unauthorized();
        if (role == "teacher" && !context.User.IsInRole("teacher") &&
            (connection.RemoteIpAddress is not { } remote ||
             (!IPAddress.IsLoopback(remote) && !remote.Equals(connection.LocalIpAddress))))
            return Results.Unauthorized();

        var (release, package, status) = Read(role);
        if (release is null) return Results.StatusCode(status);
        if (requestedVersion is null) return Results.Json(release, Config.Json);
        return requestedVersion == release.Version
            ? Results.File(package!, "application/zip", enableRangeProcessing: true)
            : Results.NotFound();
    }

    internal static LanRelease? Current(string role) => Read(role).Release;

    private static (LanRelease? Release, string? Package, int Status) Read(string role)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(School.ConfigPath))!, "updates", role);
        var manifestPath = Path.Combine(directory, "release.json");
        if (!File.Exists(manifestPath)) return (null, null, 404);
        try
        {
            var release = JsonSerializer.Deserialize<LanRelease>(File.ReadAllText(manifestPath), Config.Json);
            if (release is null || !release.IsValid(role)) return (null, null, 503);
            var package = Path.Combine(directory, release.Version + ".zip");
            return new FileInfo(package).Length == release.Bytes ? (release, package, 200) : (null, null, 503);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { return (null, null, 503); }
    }
}
