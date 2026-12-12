using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Link.Bedrock;

namespace PCL.Core.Test.Minecraft.Bedrock;

[TestClass]
public sealed class BedrockPackageCacheTests
{
    private string _root = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "PCLBedrockCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void ExistingNonEmptyPackageWithoutCompletionMarkerIsNotTrusted()
    {
        var package = Path.Combine(_root, "package.msixvc");
        File.WriteAllText(package, "old partial package");

        Assert.IsFalse(BedrockPackageCache.HasCompletionMarker(package));
        Assert.IsFalse(BedrockPackageCache.VerifyCompletedFile(package));
    }

    [TestMethod]
    public void CompletedPackageCanBeReusedAndSameLengthCorruptionIsDetected()
    {
        var package = Path.Combine(_root, "package.appxbundle");
        File.WriteAllText(package, "verified package");
        BedrockPackageCache.MarkComplete(package);

        Assert.IsTrue(BedrockPackageCache.HasCompletionMarker(package));
        Assert.IsTrue(BedrockPackageCache.VerifyCompletedFile(package));

        File.WriteAllText(package, "corrupt-package!");

        Assert.IsTrue(BedrockPackageCache.HasCompletionMarker(package), "The UI hint only checks length.");
        Assert.IsFalse(BedrockPackageCache.VerifyCompletedFile(package));
    }

    [TestMethod]
    public void EmptyPackageCannotBeMarkedComplete()
    {
        var package = Path.Combine(_root, "empty.appxbundle");
        File.WriteAllBytes(package, []);

        Assert.ThrowsExactly<InvalidDataException>(() => BedrockPackageCache.MarkComplete(package));
        Assert.IsFalse(BedrockPackageCache.HasCompletionMarker(package));
    }

    [TestMethod]
    public void DeleteRemovesPackageAndItsCompletionMarker()
    {
        var package = Path.Combine(_root, "package.appxbundle");
        File.WriteAllText(package, "verified package");
        BedrockPackageCache.MarkComplete(package);

        BedrockPackageCache.Delete(package);

        Assert.IsFalse(File.Exists(package));
        Assert.IsFalse(BedrockPackageCache.HasCompletionMarker(package));
    }
}
