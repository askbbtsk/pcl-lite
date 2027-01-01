using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Link.Bedrock;

namespace PCL;

/// <summary>
///     基岩版安装包的下载与本地存放。
///     <para>
///         目录结构（默认在启动器数据目录下，删启动器时一起走）：
///         <c>Bedrock/packages</c> 存下载到的原包，<c>Bedrock/versions</c> 存解包后的 GDK 版本，
///         <c>Bedrock/extracted</c> 存 UWP 包解出来的、等待注册的目录。
///     </para>
///     <para>
///         根目录可以用 <c>Config.Launch.BedrockDownloadDirectory</c> 换位置
///         （GDK 解包后 2 GB 起，放系统盘容易撑爆），留空时用 <c>%LOCALAPPDATA%\PCLLite\Bedrock</c>。
///     </para>
/// </summary>
public static class ModBedrockDownload
{
    internal sealed class DownloadCanceledException(string message) : OperationCanceledException(message);

    private static volatile IReadOnlyList<BedrockVersionEntry> _cache = [];
    private static readonly object CacheGate = new();
    private static long _request;

    internal static string NormalizeDirectory(string path)
    {
        path = path.Trim();
        // 旧版保存盘符时删掉了根目录的分隔符。
        return path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'
            ? path + Path.DirectorySeparatorChar : Path.TrimEndingDirectorySeparator(path);
    }

    public static string RootDirectory
    {
        get
        {
            var custom = Config.Launch.BedrockDownloadDirectory;
            return string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Paths.SharedLocalData, "Bedrock")
                : NormalizeDirectory(custom);
        }
    }
    public static string PackagesDirectory => Path.Combine(RootDirectory, "packages");
    public static string VersionsDirectory => Path.Combine(RootDirectory, "versions");
    public static string ExtractedDirectory => Path.Combine(RootDirectory, "extracted");

    /// <summary>最近一次拉到的版本列表（可能为空）。</summary>
    public static IReadOnlyList<BedrockVersionEntry> Cached => _cache;

    /// <summary>拉取版本列表并缓存。force 为 false 且已有缓存时直接返回。</summary>
    public static async Task<IReadOnlyList<BedrockVersionEntry>> LoadAsync(bool force = false,
        CancellationToken token = default)
    {
        if (!force && _cache.Count > 0) return _cache;

        long request;
        lock (CacheGate) request = ++_request;
        var entries = await BedrockVersionCatalog.FetchAsync(token).ConfigureAwait(false);
        lock (CacheGate)
        {
            if (request == _request) _cache = entries;
        }
        return entries;
    }

    /// <summary>这个版本的原包是否已经在本地。</summary>
    public static bool IsDownloaded(BedrockVersionEntry entry)
    {
        var target = GetPackagePath(entry);
        if (!File.Exists(target)) return false;
        return !string.IsNullOrWhiteSpace(entry.Md5)
            || PCL.Core.Link.Bedrock.BedrockPackageCache.HasCompletionMarker(target);
    }

    public static void DeletePackageCache(string packagePath)
        => PCL.Core.Link.Bedrock.BedrockPackageCache.Delete(packagePath);

    /// <summary>原包在本地应该叫什么。扩展名从地址推断，推断不出时按形态给默认值。</summary>
    public static string GetPackagePath(BedrockVersionEntry entry)
    {
        var extension = entry.Kind == BedrockPackageKind.Gdk ? ".msixvc" : ".appxbundle";
        if (entry.HasDirectUrl && Uri.TryCreate(entry.Meta, UriKind.Absolute, out var uri))
        {
            var fromUrl = Path.GetExtension(uri.AbsolutePath);
            if (fromUrl is ".msixvc" or ".appx" or ".appxbundle" or ".msix" or ".msixbundle")
                extension = fromUrl;
        }

        // 键里可能带括号等字符，统一清洗成安全文件名
        var safeKey = string.Concat(entry.Key.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(PackagesDirectory, $"{safeKey}{extension}");
    }

    /// <summary>
    ///     把版本解析成真实下载地址。GDK 直接用列表里的地址，UWP 走 FE3。
    ///     <para>
    ///         解析不出来时直接抛异常，把「下架」「接口报错」「连不上」三种情况分开说 ——
    ///         以前一律返回 null，上层只能提示「可能被网络拦截了」，
    ///         而实测 1.18.10.21 那种老 Beta 是微软把它从下载服务里删了，跟网络无关。
    ///     </para>
    /// </summary>
    public static async Task<string> ResolveUrlAsync(BedrockVersionEntry entry)
    {
        if (entry.HasDirectUrl) return entry.Meta;

        var result = await ModBedrockUwp.ResolveDownloadUrlAsync(entry.Meta).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Url)) return result.Url!;

        ModBase.Log($"[Bedrock] 未能解析 {entry.Key} 的下载地址（UpdateID {entry.Meta}）：" +
                    $"{result.Failure} {result.Detail}", ModBase.LogLevel.Normal);

        throw new InvalidOperationException(result.Failure switch
        {
            ModBedrockUwp.Fe3ResolveFailure.Delisted =>
                Lang.Text("Bedrock.Download.Err.Delisted", entry.Key),
            ModBedrockUwp.Fe3ResolveFailure.HttpError =>
                Lang.Text("Bedrock.Download.Err.Fe3", result.Detail),
            _ => Lang.Text("Bedrock.Download.Err.NoFe3", result.Detail)
        });
    }

    /// <summary>
    ///     用 PCL 自己的下载器把原包拉下来，返回本地路径。
    ///     <para>
    ///         走 <c>LoaderDownload</c> + <c>DownloadFile</c> 而不是自己开 <c>HttpClient</c>：
    ///         这样才会出现在右下角的下载任务栏里（进度、速度、线程数、可中止），
    ///         也才吃得到分段并发、失败重试、镜像与代理这一整套。
    ///         以前这里是一条裸 <c>ReadAsync</c> 循环，断流就只能整包重下，
    ///         用户也完全看不出在下载什么。
    ///     </para>
    /// </summary>
    /// <param name="entry">目标版本。</param>
    /// <param name="url">已经解析好的直链。</param>
    /// <param name="onProgress">进度回调，参数是 0～100 的百分比，可能在任意线程触发。</param>
    /// <param name="token">取消令牌。</param>
    public static async Task<string> DownloadWithLoaderAsync(BedrockVersionEntry entry, string url,
        Action<double>? onProgress = null, CancellationToken token = default)
    {
        var target = GetPackagePath(entry);
        Directory.CreateDirectory(PackagesDirectory);

        // 仅复用通过对应完整性校验的缓存。无 MD5 的旧缓存必须有本程序下载完成后写入的摘要标记。
        if (File.Exists(target) && !VerifyMd5(target, entry.Md5))
            DeletePackageCache(target);

        var checker = string.IsNullOrWhiteSpace(entry.Md5)
            ? new ModBase.FileChecker(minSize: 1)
            : new ModBase.FileChecker(hash: entry.Md5);

        var file = new PCL.Network.DownloadFile([url], target, checker);
        var download = new PCL.Network.Loaders.LoaderDownload(
            Lang.Text("Bedrock.Download.Task.Download", entry.Key), [file]) { ProgressWeight = 10d };

        var loader = new ModLoader.LoaderCombo<string>(
            Lang.Text("Bedrock.Download.Task.Download", entry.Key), [download]);

        using var registration = token.Register(loader.Abort);
        try
        {
            token.ThrowIfCancellationRequested();
            loader.Start();
            ModLoader.LoaderTaskbarAdd(loader);
            return await ObserveDownloadAsync(loader, download, target, onProgress).ConfigureAwait(false);
        }
        finally
        {
            // A terminal state can precede worker cleanup. Do not let a retry or
            // installation race a file worker that still owns the package.
            await download.ExecutionCompletion.ConfigureAwait(false);
        }
    }

    internal static async Task<string> ObserveDownloadAsync(ModLoader.LoaderCombo<string> loader,
        PCL.Network.Loaders.LoaderDownload download, string target, Action<double>? onProgress)
    {
        // LoaderDownload computes Progress from its files; it never raises the
        // base ProgressChanged event. Poll just this task, independently of UI.
        while (true)
        {
            switch (loader.State)
            {
                case ModBase.LoadState.Finished:
                    onProgress?.Invoke(100d);
                    return target;
                case ModBase.LoadState.Failed:
                    throw loader.Error ?? new IOException($"基岩版下载失败：{target}");
                case ModBase.LoadState.Aborted:
                    throw new DownloadCanceledException($"基岩版下载已中止：{loader.name}");
            }
            onProgress?.Invoke(Math.Clamp(download.Progress, 0d, 1d) * 100d);
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>按官方 MD5 校验；没有 MD5 时验证本机下载完成标记与文件摘要。</summary>
    public static bool VerifyMd5(string path, string expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
            return PCL.Core.Link.Bedrock.BedrockPackageCache.VerifyCompletedFile(path);

        return VerifyExpectedMd5(path, expected);
    }

    private static bool VerifyExpectedMd5(string path, string expected)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var hash = System.Security.Cryptography.MD5.HashData(stream);
            var actual = Convert.ToHexString(hash);
            var ok = string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!ok)
                ModBase.Log($"[Bedrock] MD5 不匹配：期望 {expected}，实际 {actual}", ModBase.LogLevel.Normal);
            return ok;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] MD5 校验失败", ModBase.LogLevel.Normal);
            return false;
        }
    }
}
