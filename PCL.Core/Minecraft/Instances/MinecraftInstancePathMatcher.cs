using System;
using System.IO;

namespace PCL.Core.Minecraft.Instances;

/// <summary>Matches either the instance-specific or effective game directory for a Minecraft instance.</summary>
public static class MinecraftInstancePathMatcher
{
    public static bool IsMatch(string targetPath, string? pathInstance, string? pathIndie)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var target = Normalize(targetPath);
        return Matches(target, pathInstance) || Matches(target, pathIndie);
    }

    private static bool Matches(string target, string? candidate)
        => !string.IsNullOrWhiteSpace(candidate)
           && string.Equals(target, Normalize(candidate), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
