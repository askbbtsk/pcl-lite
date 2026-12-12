using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Minecraft.Instances;

namespace PCL.Core.Test.Minecraft.Instances;

[TestClass]
public sealed class MinecraftInstancePathMatcherTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "PCLInstancePathTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void MatchesEffectiveDirectoryWhenItDiffersFromInstanceDirectory()
    {
        var instance = Path.Combine(_root, "versions", "isolated");
        var game = Path.Combine(_root, "shared-game");

        Assert.IsTrue(MinecraftInstancePathMatcher.IsMatch(game, instance, game));
        Assert.IsFalse(MinecraftInstancePathMatcher.IsMatch(Path.Combine(_root, "other"), instance, game));
    }

    [TestMethod]
    public void MatchesPathsCaseInsensitivelyAndWithDifferentTrailingSeparators()
    {
        var game = Path.Combine(_root, "shared-game");

        Assert.IsTrue(MinecraftInstancePathMatcher.IsMatch(game + Path.DirectorySeparatorChar,
            Path.Combine(_root, "isolated"), game.ToUpperInvariant()));
    }
}
