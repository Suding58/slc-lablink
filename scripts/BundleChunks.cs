using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

public static class SlcBundleChunks
{
    private const int Minimum = 8 * 1024;
    private const int Maximum = 256 * 1024;
    private static readonly uint[] Gear = CreateGearTable();

    // Boundaries follow the content so matching runtime data still aligns at different PE offsets.
    public static string[] Store(string path, ZipArchive archive, HashSet<string> stored)
    {
        var parts = new List<string>();
        var input = new byte[64 * 1024];
        var chunk = new byte[Maximum];
        var length = 0;
        uint rolling = 0;
        using (var stream = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            int bytesRead;
            while ((bytesRead = stream.Read(input, 0, input.Length)) != 0)
            {
                for (int index = 0; index < bytesRead; index++)
                {
                    byte value = input[index];
                    chunk[length++] = value;
                    rolling = unchecked((rolling << 1) + Gear[value]);
                    if (length < Minimum || (length < Maximum && (rolling & 0xFFFF) != 0)) continue;
                    parts.Add(WriteChunk(archive, stored, sha, chunk, length));
                    length = 0;
                    rolling = 0;
                }
            }
            if (length != 0) parts.Add(WriteChunk(archive, stored, sha, chunk, length));
        }
        return parts.ToArray();
    }

    private static string WriteChunk(ZipArchive archive, HashSet<string> stored, SHA256 sha, byte[] bytes, int length)
    {
        var id = BitConverter.ToString(sha.ComputeHash(bytes, 0, length)).Replace("-", "");
        if (stored.Add(id))
        {
            var entry = archive.CreateEntry(id, CompressionLevel.Optimal);
            using (var output = entry.Open()) output.Write(bytes, 0, length);
        }
        return id;
    }

    private static uint[] CreateGearTable()
    {
        var table = new uint[256];
        uint seed = 0xB0823D4F;
        for (int i = 0; i < table.Length; i++)
        {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            table[i] = seed;
        }
        return table;
    }
}
