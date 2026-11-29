namespace Classroom.Client;

public sealed record StudentDirectoryEntry(string? Prefix, string? FirstName, string? LastName,
    string? Classroom, string? StudentCode)
{
    public bool Valid() => StudentLogin.IsValidId(StudentCode) && ValidText(FirstName, required: true) &&
        ValidText(LastName, required: true) && ValidText(Prefix) && ValidText(Classroom);

    private static bool ValidText(string? text, bool required = false) =>
        (!required || !string.IsNullOrWhiteSpace(text)) &&
        (text is null || (text.Length <= 120 && !text.Any(char.IsControl)));
}

public sealed record StudentSourceStatus(string Mode, string Endpoint, bool HasKey, int Count);
public sealed record StudentApiSource(string Endpoint, string? ApiKey);
