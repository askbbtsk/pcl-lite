using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Link.Bedrock;
using PCL.Core.UI;

namespace PCL;

/// <summary>
///     基岩版下载页：列出 <see cref="BedrockVersionCatalog" /> 里的全部版本，下载原包并安装。
///     <para>
///         UWP 包（商店包）走 <see cref="ModBedrockInstaller.InstallUwp" />：解包、改清单、注册进系统；
///         GDK 包（<c>.msixvc</c>）走 <see cref="ModBedrockInstaller.InstallGdk" />：用内容密钥解到独立目录。
///         两者都是官方 CDN 上的原包，启动器只负责搬运与安装。
///     </para>
/// </summary>
public partial class PageBedrockDownload
{
    private readonly Dictionary<string, VersionView> _activeVersions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>列表最多渲染多少行：数据源有 600 多条，全塞进非虚拟化的 ItemsControl 会明显卡顿。</summary>
    private const int MaxRows = 150;

    private readonly ObservableCollection<VersionView> _views = [];
    private IReadOnlyList<BedrockVersionEntry> _all = [];
    private bool _isLoadedOnce;
    private long _reloadRequest;

    public PageBedrockDownload()
    {
        InitializeComponent();
        ListVersions.ItemsSource = _views;
        RefreshDirectoryLabel();
        Loaded += (_, _) =>
        {
            if (!_isLoadedOnce)
            {
                _isLoadedOnce = true;
                _ = ReloadAsync();
                return;
            }

            // 从「启动」页切回来时刷新已安装状态即可，不必重新联网
            RefreshStates();
        };
    }

    private async Task ReloadAsync(bool force = false)
    {
        var request = ++_reloadRequest;
        BtnRefresh.IsEnabled = false;
        LabStatus.Text = Lang.Text("Bedrock.Download.Status.Loading");

        try
        {
            var entries = await ModBedrockDownload.LoadAsync(force);
            if (request != _reloadRequest) return;
            _all = entries;
            ApplyFilter();
        }
        catch (Exception ex)
        {
            if (request != _reloadRequest) return;
            ModBase.Log(ex, "[Bedrock] 获取版本列表失败", ModBase.LogLevel.Normal);
            LabStatus.Text = Lang.Text("Bedrock.Download.Status.LoadFailed", ex.Message);
        }
        finally
        {
            if (request == _reloadRequest) BtnRefresh.IsEnabled = true;
        }
    }

    /// <summary>按当前筛选条件重建列表。</summary>
    private void ApplyFilter()
    {
        var channel = ComboChannel?.SelectedIndex ?? 0;
        var kind = ComboKind?.SelectedIndex ?? 0;

        IEnumerable<BedrockVersionEntry> query = _all;

        if (channel > 0)
        {
            var target = channel switch
            {
                1 => "Release",
                2 => "Preview",
                _ => "Beta"
            };
            query = query.Where(e => string.Equals(e.Channel, target, StringComparison.OrdinalIgnoreCase));
        }

        if (kind > 0)
        {
            var target = kind == 1 ? BedrockPackageKind.Uwp : BedrockPackageKind.Gdk;
            query = query.Where(e => e.Kind == target);
        }

        // 版本号搜索：546 条全列出来找不动，直接按文本筛
        var keyword = TextSearch?.Text?.Trim();
        if (!string.IsNullOrEmpty(keyword))
            query = query.Where(e =>
                e.Key.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                e.Version.Contains(keyword, StringComparison.OrdinalIgnoreCase));

        var matched = query.ToList();
        var shown = matched.Take(MaxRows).ToList();

        _views.Clear();
        foreach (var entry in shown) _views.Add(GetVersionView(entry));

        LabEmpty.Visibility = _views.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LabStatus.Text = matched.Count > shown.Count
            ? Lang.Text("Bedrock.Download.Status.LoadedLimited", matched.Count, shown.Count)
            : Lang.Text("Bedrock.Download.Status.Loaded", matched.Count);
    }

    private VersionView GetVersionView(BedrockVersionEntry entry) =>
        _activeVersions.TryGetValue(ModBedrockDownload.GetPackagePath(entry), out var active)
            ? active : new VersionView(entry);

    /// <summary>只刷新每一行的「已下载 / 已安装」状态，不动列表结构。</summary>
    private void RefreshStates()
    {
        foreach (var view in _views) view.RefreshState();
    }

    private void ComboFilter_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // XAML 初始化时控件可能还没建好
        if (!_isLoadedOnce || _all.Count == 0) return;
        ApplyFilter();
    }

    private void TextSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_isLoadedOnce || _all.Count == 0) return;
        ApplyFilter();
    }

    private void BtnRefresh_Click(object sender, MouseButtonEventArgs e)
    {
        _ = ReloadAsync(force: true);
    }

    private void BtnOpenFolder_Click(object sender, MouseButtonEventArgs e)
    {
        var path = ModBedrockDownload.RootDirectory;
        Directory.CreateDirectory(path);
        ModBase.OpenExplorer(path);
    }

    /// <summary>把当前下载目录写到界面上，用户一眼能看到包会落在哪。</summary>
    private void RefreshDirectoryLabel()
    {
        BtnOpenFolder.ToolTip = Lang.Text("Bedrock.Download.Directory", ModBedrockDownload.RootDirectory);
    }

    private void BtnChooseDir_Click(object sender, MouseButtonEventArgs e)
    {
        if (_activeVersions.Count != 0) return;
        var folder = SystemDialogs.SelectFolder(Lang.Text("Bedrock.Download.ChooseDir"));
        if (string.IsNullOrWhiteSpace(folder)) return;

        Config.Launch.BedrockDownloadDirectory = ModBedrockDownload.NormalizeDirectory(folder);

        RefreshDirectoryLabel();
        HintService.Hint(
            Lang.Text("Bedrock.Download.DirChanged", ModBedrockDownload.RootDirectory),
            HintType.Success);
        // 目录换了，已下载 / 已安装状态要按新目录重算
        ApplyFilter();
        _ = ReloadAsync(force: true);
        // 启动页的版本列表也扫的是这个目录
        ModBedrockRuntime.Refresh(force: true);
    }

    private async void BtnAction_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: VersionView view }) return;

        if (view.IsBusy) return;

        if (view.Installed)
        {
            HintService.Hint(Lang.Text("Bedrock.Download.AlreadyInstalled", view.Entry.Key), HintType.Info);
            return;
        }

        if (view.Entry.Kind == BedrockPackageKind.Uwp && !ModBedrockInstaller.IsDeveloperModeEnabled() &&
            ModMain.MyMsgBox(Lang.Text("Bedrock.Download.DeveloperMode.Confirm"),
                Lang.Text("Bedrock.Download.DeveloperMode"), Lang.Text("Common.Action.Continue"),
                Lang.Text("Common.Action.Cancel")) != 1)
            return;

        // 先把密钥要到手，免得下完 1 GB 才提示解不开
        if (!EnsureCik(view.Entry)) return;

        var packagePath = ModBedrockDownload.GetPackagePath(view.Entry);
        if (!_activeVersions.TryAdd(packagePath, view)) return;
        BtnChooseDir.IsEnabled = false;
        view.SetBusy(true);

        try
        {
            var hasReusablePackage = await Task.Run(() =>
                File.Exists(packagePath) && ModBedrockDownload.VerifyMd5(packagePath, view.Entry.Md5));
            if (!hasReusablePackage && File.Exists(packagePath))
                ModBedrockDownload.DeletePackageCache(packagePath);

            if (!hasReusablePackage)
            {
                view.SetStatus(Lang.Text("Bedrock.Download.Status.Resolving"));
                // 解析不出来时这里会抛，异常信息已经写清了是下架、接口报错还是连不上
                var url = await ModBedrockDownload.ResolveUrlAsync(view.Entry);

                view.SetStatus(Lang.Text("Bedrock.Download.Status.Downloading", 0d));

                // 下载交给 PCL 自己的下载器：右下角任务栏会显示进度、速度和线程数，
                // 断流能重试、能中止，也吃得到镜像与代理。这里只同步一下行内进度条。
                var downloading = true;
                try
                {
                    packagePath = await ModBedrockDownload.DownloadWithLoaderAsync(
                        view.Entry, url,
                        percent => ModBase.RunInUi(() =>
                        {
                            if (!view.IsBusy || !downloading) return;
                            view.SetProgress(percent);
                            view.SetStatus(Lang.Text("Bedrock.Download.Status.Downloading", percent));
                        }));
                }
                finally { downloading = false; }
            }

            view.SetProgress(100d);
            view.SetStatus(Lang.Text("Bedrock.Download.Status.Verifying"));
            var verified = hasReusablePackage || await Task.Run(() =>
            {
                if (!string.IsNullOrWhiteSpace(view.Entry.Md5)
                    && !ModBedrockDownload.VerifyMd5(packagePath, view.Entry.Md5))
                    return false;
                if (string.IsNullOrWhiteSpace(view.Entry.Md5))
                    PCL.Core.Link.Bedrock.BedrockPackageCache.MarkComplete(packagePath);
                return true;
            });
            if (!verified)
            {
                ModBedrockDownload.DeletePackageCache(packagePath);
                throw new InvalidOperationException(Lang.Text("Bedrock.Download.Md5Failed"));
            }

            view.SetStatus(Lang.Text("Bedrock.Download.Status.Installing"));
            string installedPath;
            using (var progress = new ModBedrockRuntime.InstallProgress(view.Entry.Key))
                installedPath = await Task.Run(() => Install(view, packagePath, progress));

            view.SetBusy(false);
            view.RefreshState();
            LabStatus.Text = Lang.Text("Bedrock.Download.Done", view.Entry.Key, installedPath);
            HintService.Hint(Lang.Text("Bedrock.Download.Done", view.Entry.Key, installedPath), HintType.Success);
            ModBase.Log($"[Bedrock] {view.Entry.Key} 安装完成：{installedPath}");
            // 新装好的版本要立刻出现在启动页列表里。
            // 必须 force：上一轮检测可能还没跑完，否则这个请求会被直接吞掉，
            // 结果就是解包完了启动页还是看不到新版本。
            ModBedrockRuntime.Refresh(force: true);
        }
        catch (ModBedrockDownload.DownloadCanceledException)
        {
            // 用户在右下角任务列表里点了 ×。取消是正常操作，不是安装失败：
            // 不弹错误框、不写失败状态，把行内进度和按钮恢复成「可以重新开始」。
            view.SetBusy(false);
            view.RefreshState();
            LabStatus.Text = Lang.Text("Bedrock.Download.Cancelled", view.Entry.Key);
            ModBase.Log($"[Bedrock] 已取消 {view.Entry.Key} 的下载");
        }
        catch (Exception ex)
        {
            view.SetBusy(false);
            view.RefreshState();
            var reason = DescribeError(ex);
            LabStatus.Text = Lang.Text("Bedrock.Download.Failed", reason);
            ModBedrockRuntime.SetState(Lang.Text("Bedrock.Download.Failed", reason), view.Entry.Key);
            ModBase.Log(ex, $"[Bedrock] 安装 {view.Entry.Key} 失败", ModBase.LogLevel.Msgbox,
                userSummary: Lang.Text("Bedrock.Download.Failed", reason));
        }
        finally
        {
            _activeVersions.Remove(packagePath);
            BtnChooseDir.IsEnabled = _activeVersions.Count == 0;
        }
    }

    /// <summary>
    ///     把下载链路里套了几层的异常拆开，给用户一句能看懂的原因。
    ///     <c>FileDownloader</c> 最后统一抛 <c>IOException("下载失败：&lt;本地路径&gt;")</c>，
    ///     真正的原因藏在 InnerException 里，直接显示外层那句话等于什么都没说。
    /// </summary>
    private static string DescribeError(Exception ex)
    {
        switch (ex)
        {
            case AggregateException { InnerExceptions.Count: > 0 } agg:
                return DescribeError(agg.InnerExceptions[0]);
            case IOException { InnerException: { } inner }:
                return DescribeError(inner);
            case OperationCanceledException:
                return Lang.Text("Bedrock.Download.Interrupted");
            case TimeoutException { InnerException: { } inner }:
                return DescribeError(inner);
            default:
                return string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
        }
    }

    /// <summary>按包形态安装。UWP 注册进系统，GDK 解包到独立目录。</summary>
    private static string Install(VersionView view, string packagePath, ModBedrockRuntime.InstallProgress progress)
    {
        var entry = view.Entry;

        if (entry.Kind == BedrockPackageKind.Uwp)
            return ModBedrockInstaller.InstallUwp(packagePath, entry.Key,
                text => ModBase.RunInUi(() =>
                {
                    if (progress.Update(text, entry.Key)) view.SetStatus(text);
                }));

        var reporter = new ExtractProgressReporter(view, progress);
        return ModBedrockInstaller.InstallGdk(packagePath, entry.Key,
            reporter.Report,
            preview: ModBedrockCik.IsPreviewChannel(entry.Channel));
    }

    /// <summary>
    ///     解包进度上报器：把「每个文件一次」的高频回调压成「每 1% 一次」。
    ///     <para>
    ///         一个 GDK 包有一万多个文件，回调也就有一万多次。原来每次都在 UI 线程上
    ///         改状态文字、刷左栏卡片，渲染线程被这一万多次更新堵死，窗口直接卡住不动。
    ///         这里做两件事：同一整数百分比内不重复上报；同一时刻最多挂一个待执行的 UI 更新，
    ///         期间来的新进度只覆盖待处理的值，不会再排出一条一万多长的队列。
    ///     </para>
    ///     <para>解包本身仍然跑在后台线程，这里只负责把结果安全地送回 UI。</para>
    /// </summary>
    private sealed class ExtractProgressReporter
    {
        private readonly VersionView _view;
        private readonly ModBedrockRuntime.InstallProgress _progress;
        private readonly string _versionKey;
        private readonly object _gate = new();

        private int _lastStep = -1;
        private bool _scheduled;
        private double _pendingPercent;
        private string? _pendingStatus;
        private string? _pendingDetail;

        public ExtractProgressReporter(VersionView view, ModBedrockRuntime.InstallProgress progress)
        {
            _view = view;
            _progress = progress;
            _versionKey = view.Entry.Key;
        }

        /// <summary>解包进度回调，可能在任意线程被调用。</summary>
        public void Report(string name, int index, int total)
        {
            var percent = total > 0 ? index * 100d / total : 0d;
            var step = (int)Math.Floor(Math.Clamp(percent, 0d, 100d));

            lock (_gate)
            {
                // 没跨过整位百分比就不必打扰界面
                if (step == _lastStep) return;
                _lastStep = step;

                _pendingPercent = percent;
                _pendingStatus = Lang.Text("Bedrock.Download.Status.Extracting", step);
                _pendingDetail = string.IsNullOrWhiteSpace(name)
                    ? _versionKey
                    : $"{_versionKey} · {Lang.Text("Bedrock.Download.Status.ExtractingFile", name)}";

                // 已经有一个更新在排队了，它会顺带把最新值刷出去
                if (_scheduled) return;
                _scheduled = true;
            }

            ModBase.RunInUi(Flush);
        }

        /// <summary>把最后一次进度刷到界面上。UI 线程。</summary>
        private void Flush()
        {
            double percent;
            string? status;
            string? detail;

            lock (_gate)
            {
                _scheduled = false;
                percent = _pendingPercent;
                status = _pendingStatus;
                detail = _pendingDetail;
                _pendingStatus = null;
                _pendingDetail = null;
            }

            if (status is null || !_progress.Update(status, detail ?? _versionKey)) return;

            _view.SetProgress(percent);
            _view.SetStatus(status);
        }
    }

    /// <summary>
    ///     GDK 包解包必须有内容密钥。没有时弹输入框让用户填，填了才继续，
    ///     避免「下载完 1 GB 才发现解不开」。返回 true 表示可以继续安装。
    /// </summary>
    private bool EnsureCik(BedrockVersionEntry entry)
    {
        if (entry.Kind != BedrockPackageKind.Gdk) return true;

        var preview = ModBedrockCik.IsPreviewChannel(entry.Channel);

        // 预览版和正式版用的不是同一把密钥，不能拿正式版的凑合：
        // 那样能「解」出文件，但加密区域全是无效 DLL，等启动才报「损坏的映像」。
        // 所以这里按通道分别要密钥，并且存回各自的位置。
        if (ModBedrockCik.Resolve(preview) is not null) return true;

        var input = ModMain.MyMsgBoxInput(
            Lang.Text(preview ? "Bedrock.Cik.PreviewTitle" : "Bedrock.Cik.Title"),
            Lang.Text(preview ? "Bedrock.Cik.PreviewDescription" : "Bedrock.Cik.Description"),
            preview ? Config.Launch.BedrockPreviewCik : Config.Launch.BedrockReleaseCik,
            hintText: Lang.Text("Bedrock.Cik.Hint"));

        if (string.IsNullOrWhiteSpace(input))
        {
            HintService.Hint(
                Lang.Text(preview ? "Bedrock.Cik.PreviewSkipped" : "Bedrock.Cik.Skipped"),
                HintType.Warning);
            return false;
        }

        if (!ModBedrockCik.IsValid(input))
        {
            HintService.Hint(Lang.Text("Bedrock.Cik.Invalid", ModBedrockCik.MinLength), HintType.Error);
            return false;
        }

        ModBedrockCik.Save(preview, input);
        RefreshStates();
        return true;
    }

    /// <summary>列表项：把 <see cref="BedrockVersionEntry" /> 摊平成可直接绑定的字段。</summary>
    public sealed class VersionView : INotifyPropertyChanged
    {
        private const double BarWidth = 220d;

        private string _status = "";
        private double _progress;
        private Visibility _progressVisibility = Visibility.Collapsed;
        private bool _isBusy;

        public VersionView(BedrockVersionEntry entry)
        {
            Entry = entry;
            RefreshState();
        }

        public BedrockVersionEntry Entry { get; }

        public string Title => Entry.Key;

        public string Badge =>
            $"{ChannelName(Entry.Channel)} · {(Entry.Kind == BedrockPackageKind.Uwp ? "UWP" : "GDK")}";

        public string Subtitle => string.IsNullOrWhiteSpace(Entry.Date)
            ? Entry.Version
            : $"{Entry.Version} · {Entry.Date}";

        public string Status
        {
            get => _status;
            private set => SetField(ref _status, value);
        }

        public double ProgressWidth => _progress / 100d * BarWidth;

        public Visibility ProgressVisibility
        {
            get => _progressVisibility;
            private set => SetField(ref _progressVisibility, value);
        }

        public string ActionText => IsBusy
            ? Lang.Text("Bedrock.Download.Action.Working")
            : Installed ? Lang.Text("Bedrock.Download.Action.Installed")
                : Lang.Text("Bedrock.Download.Action.DownloadAndInstall");

        public bool CanStart => !IsBusy && !Installed;

        public bool Installed { get; private set; }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetField(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(ActionText));
                    OnPropertyChanged(nameof(CanStart));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>重新读一次本地状态：没下载 / 已下载 / 已安装。</summary>
        public void RefreshState()
        {
            if (IsBusy) return;
            Installed = CheckInstalled(Entry);
            if (Installed)
                Status = Lang.Text("Bedrock.Download.State.Installed");
            else if (ModBedrockDownload.IsDownloaded(Entry))
                Status = Lang.Text("Bedrock.Download.State.Downloaded");
            else if (NeedsCik)
                Status = Lang.Text("Bedrock.Download.State.NeedCik");
            else
                Status = Lang.Text("Bedrock.Download.State.NotInstalled");

            if (Installed || !IsBusy) SetProgress(0d);
            OnPropertyChanged(nameof(ActionText));
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(Status));
        }

        /// <summary>GDK 包且当前没有可用内容密钥：能下载，但解不开。</summary>
        public bool NeedsCik =>
            Entry.Kind == BedrockPackageKind.Gdk &&
            ModBedrockCik.Resolve(ModBedrockCik.IsPreviewChannel(Entry.Channel)) is null;

        public void SetStatus(string text)
        {
            Status = text;
        }

        public void SetProgress(double percent)
        {
            _progress = Math.Clamp(percent, 0d, 100d);
            ProgressVisibility = percent is > 0d and < 100d ? Visibility.Visible : Visibility.Collapsed;
            OnPropertyChanged(nameof(ProgressWidth));
        }

        public void SetBusy(bool busy)
        {
            IsBusy = busy;
            if (!busy) SetProgress(0d);
        }

        private static bool CheckInstalled(BedrockVersionEntry entry)
        {
            try
            {
                if (entry.Kind == BedrockPackageKind.Gdk)
                    return ModBedrockGdk.IsInstalled(
                        ModBedrockUwp.GetVersionDirectory(ModBedrockDownload.VersionsDirectory, entry.Key));

                var root = ModBedrockUwp.GetVersionDirectory(ModBedrockDownload.ExtractedDirectory, entry.Key);
                return !File.Exists(Path.Combine(root, ModBedrockInstaller.PendingInstallMarker)) &&
                       (HasPackage(root) || HasPackage(Path.Combine(root, "inner")));

                static bool HasPackage(string path) => File.Exists(Path.Combine(path, "AppxManifest.xml")) &&
                                                       File.Exists(Path.Combine(path, BedrockService.ExecutableName));
            }
            catch (Exception)
            {
                // 版本键不合法之类的，当作没装
                return false;
            }
        }

        private static string ChannelName(string channel) => channel.ToUpperInvariant() switch
        {
            "RELEASE" => Lang.Text("Bedrock.Channel.Release"),
            "PREVIEW" => Lang.Text("Bedrock.Channel.Preview"),
            "BETA" => Lang.Text("Bedrock.Channel.Beta"),
            _ => channel
        };

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? property = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(property);
            return true;
        }

        private void OnPropertyChanged(string? property)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }
}
