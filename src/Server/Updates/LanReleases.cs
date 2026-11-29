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

        var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(School.ConfigPath))!, "updates", role);
        var manifestPath = Path.Combine(directory, "release.json");
        if (!File.Exists(manifestPath)) return Results.NotFound();
        LanRelease? release;
        try { release = JsonSerializer.Deserialize<LanRelease>(File.ReadAllText(manifestPath), Config.Json); }
        catch (Exception error) when (error is IOException or JsonException) { return Results.StatusCode(503); }
        if (release is null || !release.IsValid(role)) return Results.StatusCode(503);

        var package = Path.Combine(directory, release.Version + ".zip");
        if (!File.Exists(package) || new FileInfo(package).Length != release.Bytes) return Results.StatusCode(503);
        if (requestedVersion is null) return Results.Json(release, Config.Json);
        return requestedVersion == release.Version
            ? Results.File(package, "application/zip", enableRangeProcessing: true)
            : Results.NotFound();
    }
}
