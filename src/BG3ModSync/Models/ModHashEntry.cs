
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BG3ModSync.Models;

public class ModHashEntry
{
    /// <summary>
    /// Category type: LOADORDER, PAK, JSON, or GAMEDATA.
    /// </summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// 64-bit XXH3 hash in 16-character lowercase hexadecimal format.
    /// </summary>
    public string Hash { get; set; } = "0000000000000000";

    /// <summary>
    /// Logical identifier / relative name.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Absolute file path on the host machine.
    /// </summary>
    public string DirectFilePath { get; set; } = "";

    /// <summary>
    /// Size in bytes (optional metadata).
    /// </summary>
    public long FileSize { get; set; }

    public string Key => $"{Type}::{Name}";

    public string ToModHashLine()
    {
        return $"{{{Type}}} {{{Hash}}} {{{Name}}} {{{DirectFilePath}}}";
    }

    /// <summary>
    /// Generates a deterministic file URL shared by host and client.
    /// </summary>
    public string GetNginxRelativeUrl()
    {
        if (string.IsNullOrWhiteSpace(DirectFilePath))
        {
            throw new InvalidOperationException(
                $"Manifest entry '{Key}' has no direct file path.");
        }

        string normalizedPath = NormalizeFilePath(DirectFilePath);

        byte[] pathBytes = Encoding.UTF8.GetBytes(normalizedPath);
        byte[] digest = SHA256.HashData(pathBytes);

        string fileId = Convert.ToHexString(digest).ToLowerInvariant();

        return $"/file/{fileId}";
    }

    /// <summary>
    /// Normalizes Windows paths consistently on host and client.
    /// </summary>
    private static string NormalizeFilePath(string path)
    {
        string normalized = path.Trim().Replace('/', '\\');

        if (normalized.Length < 3 ||
            !char.IsLetter(normalized[0]) ||
            normalized[1] != ':' ||
            normalized[2] != '\\')
        {
            throw new InvalidOperationException(
                $"Unsupported manifest file path: '{path}'.");
        }

        return char.ToUpperInvariant(normalized[0]) + normalized.Substring(1);
    }
}
