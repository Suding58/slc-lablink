using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Classroom.Client;

[SupportedOSPlatform("windows")]
public static class StationSettingsPassword
{
    private const string RegistryKey = @"SOFTWARE\SLC LabLink\StationSettings";
    private const int Iterations = 210000;
    private const int SaltLength = 16;
    private const int HashLength = 32;

    public static bool Valid(string? value) => value is { Length: >= 8 and <= 128 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    public static bool IsConfigured => Read() is not null;

    public static bool Verify(string value)
    {
        if (!Valid(value) || Read() is not { } record) return false;
        var hash = Rfc2898DeriveBytes.Pbkdf2(value, record.AsSpan(0, SaltLength), Iterations, HashAlgorithmName.SHA256, HashLength);
        return CryptographicOperations.FixedTimeEquals(hash, record.AsSpan(SaltLength));
    }

    public static void Set(string value)
    {
        if (!Valid(value)) throw new InvalidDataException("รหัสตั้งค่าต้องมีอย่างน้อย 8 ตัวอักษร");
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Rfc2898DeriveBytes.Pbkdf2(value, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        using var key = Registry.LocalMachine.CreateSubKey(RegistryKey);
        key.SetValue("PasswordV1", salt.Concat(hash).ToArray(), RegistryValueKind.Binary);
    }

    private static byte[]? Read()
    {
        using var key = Registry.LocalMachine.OpenSubKey(RegistryKey);
        return key?.GetValue("PasswordV1") is byte[] { Length: SaltLength + HashLength } record ? record : null;
    }
}
