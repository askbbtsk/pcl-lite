using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PCL.Core.Link.Bedrock;

/// <summary>Integrity metadata for downloaded Bedrock packages whose catalog entry has no publisher hash.</summary>
public static class BedrockPackageCache
{
    private sealed record CompletionMarker(int SchemaVersion, long Length, string Sha256);

    private static string MarkerPath(string packagePath) => Path.GetFullPath(packagePath) + ".pclcomplete";

    /// <summary>Fast UI hint. It checks the completed marker and length; callers installing the package must also verify its digest.</summary>
    public static bool HasCompletionMarker(string packagePath)
    {
        try
        {
            if (!File.Exists(packagePath)) return false;
            var marker = ReadMarker(packagePath);
            return marker is not null && new FileInfo(packagePath).Length == marker.Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Checks both the recorded length and a fresh SHA-256 before a cached package is reused.</summary>
    public static bool VerifyCompletedFile(string packagePath)
    {
        try
        {
            if (!File.Exists(packagePath)) return false;
            var marker = ReadMarker(packagePath);
            if (marker is null) return false;

            var info = new FileInfo(packagePath);
            if (info.Length == 0 || info.Length != marker.Length) return false;
            using var stream = File.OpenRead(packagePath);
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(actual, marker.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Writes a marker only after the download task has completed successfully.</summary>
    public static void MarkComplete(string packagePath)
    {
        var path = Path.GetFullPath(packagePath);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) throw new InvalidDataException("Cannot mark an empty Bedrock package as complete.");

        string digest;
        using (var stream = File.OpenRead(path))
            digest = Convert.ToHexString(SHA256.HashData(stream));

        var markerPath = MarkerPath(path);
        var temporaryPath = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var marker = new CompletionMarker(1, info.Length, digest);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(marker));
            File.Move(temporaryPath, markerPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static void Delete(string packagePath)
    {
        if (File.Exists(packagePath)) File.Delete(packagePath);
        var markerPath = MarkerPath(packagePath);
        if (File.Exists(markerPath)) File.Delete(markerPath);
    }

    private static CompletionMarker? ReadMarker(string packagePath)
    {
        var markerPath = MarkerPath(packagePath);
        if (!File.Exists(markerPath)) return null;
        var marker = JsonSerializer.Deserialize<CompletionMarker>(File.ReadAllText(markerPath));
        return marker is { SchemaVersion: 1, Length: > 0, Sha256.Length: 64 } ? marker : null;
    }
}
