using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Client;

namespace Classroom.Server;

sealed record DirectoryStudent(string StudentCode, string? Name = null, string? Classroom = null);
sealed class StudentDirectoryUnavailableException : Exception;

sealed class StudentDirectory : IDisposable
{
    private const string KeyName = "STUDENT_LOOKUP_API_KEY";
    private const string EndpointName = "STUDENT_LOOKUP_API_URL";
    private static readonly TimeSpan OfflineValidity = TimeSpan.FromDays(7);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
    private readonly string? apiKey;
    private readonly string? apiEndpoint;
    private readonly HashSet<string> localIds;
    private readonly HttpClient http;
    private readonly DirectoryStudent? mockStudent;
    private readonly StudentSourceStore? sources;

    private readonly ActivityStore store;
    private readonly TimeProvider clock;
    private readonly ConcurrentDictionary<string, long> retryAfter = new();

    public StudentDirectory(string[] localIds, string? environmentFile, ActivityStore store, string? mockFile = null,
        StudentSourceStore? sources = null)
        : this(localIds, mockFile is null ? LegacyKey(environmentFile, sources) : null,
            new SocketsHttpHandler { AllowAutoRedirect = false }, store, sources: sources,
            apiEndpoint: mockFile is null ? LoadEndpoint(environmentFile, sources) : null)
    {
        if (mockFile is not null)
        {
            var record = JsonSerializer.Deserialize<StudentDirectoryEntry>(File.ReadAllText(mockFile), Config.Json);
            mockStudent = record?.StudentCode is { } code && StudentLogin.IsValidId(code)
                ? ToStudent(record, code) : null;
            if (mockStudent is null)
                throw new InvalidDataException("The mock student must contain a valid studentCode, firstName and lastName.");
        }
    }

    internal StudentDirectory(string[] localIds, string? apiKey, HttpMessageHandler transport,
        ActivityStore store, TimeProvider? clock = null, StudentSourceStore? sources = null, string? apiEndpoint = null)
    {
        this.apiEndpoint = apiEndpoint;
        this.apiKey = apiEndpoint is null ? null : apiKey;
        this.store = store;
        this.clock = clock ?? TimeProvider.System;
        this.sources = sources;
        this.localIds = new HashSet<string>(localIds, StringComparer.Ordinal);
        http = new HttpClient(transport)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 16384
        };
    }

    public StudentSourceStatus Status()
    {
        if (sources?.Current is { } configured)
            return new(configured.Config.Mode, configured.Config.Endpoint,
                configured.Config.ApiKey is not null || configured.Config.Endpoint == apiEndpoint && apiKey is not null,
                configured.Config.Mode == "api" ? 0 : configured.Roster.Count);
        return new(mockStudent is not null ? "mock" : apiKey is not null ? "api" : "legacy",
            apiEndpoint ?? "", apiKey is not null, mockStudent is not null ? 1 : apiKey is null ? localIds.Count : 0);
    }

    public void UseApi(StudentApiSource settings) => sources!.UseApi(settings, apiEndpoint, apiKey);

    public async Task<DirectoryStudent?> Find(string studentId, CancellationToken stop)
    {
        var configured = sources?.Current;
        if (configured is { Config.Mode: not "api" })
            return configured.Roster.TryGetValue(studentId, out var entry) ? ToStudent(entry, studentId) : null;
        if (configured is null && mockStudent is { } fixture) return fixture.StudentCode == studentId ? fixture : null;
        var endpoint = configured?.Config.Endpoint ?? apiEndpoint;
        var key = configured?.Config.ApiKey ?? (endpoint == apiEndpoint ? apiKey : null);
        if (endpoint is null || key is null) return localIds.Contains(studentId) ? new DirectoryStudent(studentId) : null;
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint + "\n" + key))) + ":";
        var cacheKey = scope + studentId;

        stop.ThrowIfCancellationRequested();
        if (retryAfter.TryGetValue(scope, out long retry) && clock.GetUtcNow().UtcTicks < retry)
            return OfflineStudent(studentId, cacheKey);
        try
        {
            var student = await FindOnline(studentId, endpoint, key, stop);
            if (!ReferenceEquals(configured, sources?.Current)) throw new StudentDirectoryUnavailableException();
            if (student is null) store.ForgetVerifiedStudent(cacheKey);
            else store.RememberVerifiedStudent(cacheKey, clock.GetUtcNow(), OfflineValidity);
            return student;
        }
        catch (StudentDirectoryUnavailableException) when (!stop.IsCancellationRequested && ReferenceEquals(configured, sources?.Current))
        {
            retryAfter[scope] = (clock.GetUtcNow() + RetryDelay).UtcTicks;
            return OfflineStudent(studentId, cacheKey);
        }
    }

    private DirectoryStudent OfflineStudent(string studentId, string cacheKey) =>
        store.HasVerifiedStudent(cacheKey, clock.GetUtcNow())
            ? new DirectoryStudent(studentId)
            : throw new StudentDirectoryUnavailableException();

    private async Task<DirectoryStudent?> FindOnline(string studentId, string endpoint, string key, CancellationToken stop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "?studentCode=" + Uri.EscapeDataString(studentId));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try
        {
            using var response = await http.SendAsync(request, stop);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new StudentDirectoryUnavailableException();
            var record = await response.Content.ReadFromJsonAsync<StudentDirectoryEntry>(cancellationToken: stop);
            return ToStudent(record, studentId) ?? throw new StudentDirectoryUnavailableException();
        }
        catch (Exception error) when (!stop.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            // Upstream messages and URLs can include student data.
            throw new StudentDirectoryUnavailableException();
        }
    }

    private static DirectoryStudent? ToStudent(StudentDirectoryEntry? record, string code)
    {
        if (record is null || record.StudentCode != code || !record.Valid()) return null;
        var name = string.Join(" ", new[] { record.Prefix, record.FirstName, record.LastName }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));
        var classroom = string.IsNullOrWhiteSpace(record.Classroom) ? null : record.Classroom.Trim();
        return new DirectoryStudent(code, name, classroom);
    }

    private static string? LoadKey(string? environmentFile)
    {
        var value = ReadSetting(KeyName, environmentFile);
        if (value is null && environmentFile is not null)
            throw new InvalidOperationException("The server's student lookup environment file does not define STUDENT_LOOKUP_API_KEY.");
        return value is null ? null : ValidateKey(value);
    }

    private static string? LoadEndpoint(string? environmentFile, StudentSourceStore? sources)
    {
        try
        {
            var value = ReadSetting(EndpointName, environmentFile);
            return value is null ? null : StudentSourceStore.NormalizeEndpoint(value);
        }
        catch (Exception error) when (sources?.Current is not null &&
            error is InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    private static string? ReadSetting(string name, string? environmentFile)
    {
        var current = Environment.GetEnvironmentVariable(name)?.Trim();
        if (!string.IsNullOrEmpty(current)) return current;
        if (environmentFile is null) return null;

        try
        {
            foreach (var rawLine in File.ReadLines(environmentFile))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
                var separator = line.IndexOf('=');
                if (separator < 0 || line[..separator].Trim() != name) continue;
                var value = line[(separator + 1)..].Trim();
                if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
                    value = value[1..^1];
                return value;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Cannot open the server's student lookup environment file.");
        }
        return null;
    }

    private static string? LegacyKey(string? environmentFile, StudentSourceStore? sources)
    {
        try { return LoadKey(environmentFile); }
        catch (InvalidOperationException) when (sources?.Current is not null) { return null; }
    }

    internal static string ValidateKey(string key)
    {
        if (key.Length is < 1 or > 4096 || key.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException("STUDENT_LOOKUP_API_KEY is invalid.");
        return key;
    }

    public void Dispose() => http.Dispose();

}
