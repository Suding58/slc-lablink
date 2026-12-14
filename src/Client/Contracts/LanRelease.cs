using System.Text.Json.Serialization;

namespace Classroom.Client;

public sealed record LanRelease(string Role, string Version, long Bytes, string Sha256, string? DisplayVersion = null,
    bool FullStation = false)
{
    public const long MaxBytes = 500L * 1024 * 1024;
    [JsonIgnore] public string PublicVersion => DisplayVersion ?? Version;

    public bool IsValid(string expectedRole) =>
        Role == expectedRole && IsThreePartVersion(Version) &&
        (DisplayVersion is null || IsThreePartVersion(DisplayVersion)) &&
        Bytes is > 0 and <= MaxBytes && Sha256 is { Length: 64 } && Sha256.All(Uri.IsHexDigit);

    public static bool IsThreePartVersion(string? value) => value is { Length: <= 32 } && System.Version.TryParse(value, out var version) &&
        version.Build >= 0 && version.Revision == -1 && version.ToString(3) == value;
}
