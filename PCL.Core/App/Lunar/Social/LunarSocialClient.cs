using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App.Localization;
using PCL.Core.Logging;

namespace PCL.Core.App.Lunar.Social;

/// <summary>
///     Lunar 后端的连接（<c>wss://websocket.lunarclientprod.com/launcher-v3</c>），
///     负责握手、RPC 与推送分发。好友与私聊都挂在它上面。
///     <para>
///         一开连接先发一条<b>裸的</b> <c>Handshake</c>（没有信封），之后才是
///         <c>ServerboundWebSocketMessage</c> / <c>ClientboundWebSocketMessage</c>。
///         官方启动器握手成功后会把所有服务并行 <c>Login</c> 一遍，这里只做好友和会话两个。
///     </para>
///     <para>
///         线程模型：一条收包循环 + 一把写锁。RPC 用「自增 id → TaskCompletionSource」
///         对上号，推送直接在收包线程上抛事件（订阅方自己切 UI 线程）。
///     </para>
/// </summary>
public sealed class LunarSocialClient : IAsyncDisposable
{
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(20);

    private readonly string _installationId;
    private string _launcherVersion;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<byte[]>> _pending = new(StringComparer.Ordinal);
    private readonly object _pendingLock = new();
    private readonly List<LunarFriend> _friends = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _disposeLock = new();
    private Task? _disposeTask;

    private ClientWebSocket? _socket;
    private Task? _receiveLoop;
    private int _requestCounter;
    private LunarUuid _selfUuid;
    private string _selfName = string.Empty;
    private volatile bool _connected;

    public LunarSocialClient(string installationId, string? launcherVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        _installationId = installationId;
        _launcherVersion = string.IsNullOrWhiteSpace(launcherVersion)
            ? LunarSocialProtocol.ResolveLauncherVersion()
            : launcherVersion;
    }

    /// <summary>
    ///     握手上报的启动器版本（<c>launcherVersion.semver</c>）。
    ///     <para>
    ///         服务端校验<b>下限</b>，所以每次连接前都应当把它刷成官方最新正式版
    ///         （<see cref="LunarSocialProtocol.ResolveLauncherVersion" />）。
    ///         连接成功后如果服务端不认首选值，这里会被改成实际被接受的候选值。
    ///     </para>
    /// </summary>
    public string LauncherVersion
    {
        get => _launcherVersion;
        set
        {
            if (!string.IsNullOrWhiteSpace(value)) _launcherVersion = value;
        }
    }

    /// <summary>连接状态变了（连上 / 断开）。</summary>
    public event Action? StateChanged;

    /// <summary>好友列表刷新了。</summary>
    public event Action? FriendsChanged;

    /// <summary>收到一条私聊消息。<c>参数：会话 id、消息</c>。</summary>
    public event Action<string, LunarChatMessage>? MessageReceived;

    public bool IsConnected => _connected;

    /// <summary>上一次断开的原因（WebSocket 关闭码 + 说明），诊断用。</summary>
    public string? LastCloseReason { get; private set; }

    public IReadOnlyList<LunarFriend> Friends
    {
        get
        {
            lock (_friends) return _friends.ToArray();
        }
    }

    /// <summary>连上并完成握手。重复调用会先断开旧连接。</summary>
    public async Task ConnectAsync(string accessToken, LunarUuid uuid, string username,
        CancellationToken cancellationToken = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        _selfUuid = uuid;
        _selfName = username;

        // 认证服务不看版本号（实测 3.3.0 到 99.0.0 一律放行），只有资产服务器的握手校验。
        // 所以 JWT 只换一次，版本被拒时不必重新认证，省掉一次 Mojang session join。
        var jwt = await LunarAuthenticator.GetLauncherJwtAsync(accessToken, uuid, username, _launcherVersion,
                cancellationToken)
            .ConfigureAwait(false);

        var candidates = LunarSocialProtocol.GetLauncherVersionCandidates(_launcherVersion);
        var preferred = _launcherVersion;
        ClientWebSocket? socket = null;
        var rejected = new List<string>(candidates.Count);

        foreach (var candidate in candidates)
        {
            socket = await TryOpenSocketAsync(candidate, jwt, uuid, username, rejected, cancellationToken)
                .ConfigureAwait(false);
            if (socket is null) continue;

            if (candidate != preferred)
                LogWrapper.Info("Lunar", $"服务端不认启动器版本 {preferred}，改用 {candidate} 握手成功");
            _launcherVersion = candidate;
            break;
        }

        if (socket is null)
        {
            throw new LunarSocialException(rejected.Count == 0
                ? "连不上 Lunar 后端"
                : "Lunar 服务端拒绝了当前启动器版本（试过 " + string.Join(" / ", rejected) +
                  "）。通常是 Lunar 刚更新、把最低版本提高了，等 PCL 更新即可。");
        }

        _socket = socket;
        _connected = true;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(socket, _lifetime.Token), CancellationToken.None);
        StateChanged?.Invoke();

        // 官方启动器会并行登录各个服务；每个服务独立重试，单个服务失败不影响其它服务。
        try
        {
            await Task.WhenAll(
                LoginServiceWithRetryAsync(LunarSocialProtocol.FriendService,
                    token => LoadFriendsAsync(token), cancellationToken),
                LoginServiceWithRetryAsync(LunarSocialProtocol.ConversationService,
                    async token =>
                    {
                        await CallAsync(LunarSocialProtocol.ConversationService, "Login",
                            LunarSocialProtocol.EncodeConversationLogin(), token).ConfigureAwait(false);
                    }, cancellationToken))
                .ConfigureAwait(false);
        }
        catch
        {
            await DisconnectAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Task LoginServiceWithRetryAsync(string serviceName, Func<CancellationToken, Task> login,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(login);
        return LunarSocialServiceLoginRetry.RunAsync(serviceName, login,
            () => _socket?.State == WebSocketState.Open, cancellationToken, delayAsync);
    }

    /// <summary>
    ///     用指定版本号握一次手。
    ///     <para>
    ///         成功返回已经收下第一帧的 socket；版本被服务端拒掉返回 <see langword="null" />
    ///         （同时把这次用的版本记进 <paramref name="rejected" />），其它失败直接抛。
    ///     </para>
    ///     <para>
    ///         握手成功的第一帧是 <c>SessionIdentifyPush</c>，这里就地交给
    ///         <see cref="HandleFrame" />，免得启动收包循环之后把它漏掉。
    ///     </para>
    /// </summary>
    private async Task<ClientWebSocket?> TryOpenSocketAsync(string version, string jwt, LunarUuid uuid,
        string username, List<string> rejected, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Accept", "application/x-protobuf");

        try
        {
            await PCL.Core.IO.Net.Consent.NetworkConnectionManager.ConnectWebSocketAsync(socket,
                    new("Lunar friends", PCL.Core.IO.Net.Consent.NetworkPurpose.Lunar),
                    new Uri(LunarSocialProtocol.AssetServerUrl), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            socket.Dispose();
            throw new LunarSocialException("连不上 Lunar 后端：" + ex.Message, ex);
        }

        try
        {
            var handshake = LunarSocialProtocol.EncodeHandshake(jwt, uuid, username, _installationId, version);
            await SendRawAsync(socket, handshake, cancellationToken).ConfigureAwait(false);

            var buffer = new byte[64 * 1024];
            var (frame, closeReason) = await ReceiveFrameAsync(socket, buffer, cancellationToken)
                .ConfigureAwait(false);

            if (frame is not null)
            {
                HandleFrame(frame);
                return socket;
            }

            socket.Dispose();
            LastCloseReason = closeReason;

            if (closeReason is not null &&
                closeReason.Contains("Unsupported launcher version", StringComparison.OrdinalIgnoreCase))
            {
                rejected.Add(version);
                return null;
            }

            throw new LunarSocialException("Lunar 后端在握手阶段就断开了连接（" + closeReason + "）");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        var socket = _socket;
        var receiveLoop = _receiveLoop;
        _socket = null;
        _receiveLoop = null;
        _connected = false;
        FailAllPending("连接已断开");

        if (socket is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    // The receive loop owns ReceiveAsync, including the peer's close reply.
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, timeout.Token)
                            .ConfigureAwait(false);
                }
                finally
                {
                    _writeGate.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or OperationCanceledException)
            {
                // 已经断了就算了
            }
            finally
            {
                socket.Dispose();
            }
        }

        if (receiveLoop is not null) await receiveLoop.ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    /// <summary>重新拉一遍好友列表。</summary>
    public async Task LoadFriendsAsync(CancellationToken cancellationToken = default)
    {
        var output = await CallAsync(LunarSocialProtocol.FriendService, "Login",
            LunarSocialProtocol.EncodeEmptyMessage(), cancellationToken).ConfigureAwait(false);

        var friends = LunarSocialProtocol.DecodeFriendLoginResponse(output);
        lock (_friends)
        {
            _friends.Clear();
            _friends.AddRange(friends);
        }

        FriendsChanged?.Invoke();
    }

    /// <summary>拉会话列表（按最近活跃排序，由服务端决定）。</summary>
    public async Task<IReadOnlyList<LunarConversation>> GetConversationsAsync(int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var output = await CallAsync(LunarSocialProtocol.ConversationService, "GetConversations",
                LunarSocialProtocol.EncodeGetConversations(limit), cancellationToken)
            .ConfigureAwait(false);
        return LunarSocialProtocol.DecodeConversations(output, _selfUuid.ToString()).Conversations;
    }

    /// <summary>
    ///     拿到「和这个好友的会话」。已经有会话就直接返回原来那个 id，没有就新建一个。
    /// </summary>
    public async Task<string> OpenConversationAsync(string friendUuid,
        CancellationToken cancellationToken = default)
    {
        var output = await CallAsync(LunarSocialProtocol.ConversationService, "CreateConversation",
                LunarSocialProtocol.EncodeCreateConversation(LunarSocialProtocol.ConversationTypeFriend,
                    LunarUuid.Parse(friendUuid)), cancellationToken)
            .ConfigureAwait(false);

        var (status, conversation) = LunarSocialProtocol.DecodeCreateConversationResponse(output,
            _selfUuid.ToString());
        if (conversation is null || conversation.Id.Length == 0)
            throw new LunarSocialException($"建会话失败（状态 {status}）");

        return conversation.Id;
    }

    /// <summary>拉某段会话的历史消息。</summary>
    public async Task<IReadOnlyList<LunarChatMessage>> LoadMessagesAsync(string friendUuid, string conversationId,
        CancellationToken cancellationToken = default)
    {
        var reference = LunarSocialProtocol.EncodeConversationReference(
            LunarUuid.Parse(friendUuid), LunarUuid.Parse(conversationId));
        var output = await CallAsync(LunarSocialProtocol.ConversationService, "LoadConversation",
                LunarSocialProtocol.EncodeLoadConversation(reference), cancellationToken)
            .ConfigureAwait(false);
        return LunarSocialProtocol.DecodeConversationMessages(output, _selfUuid.ToString());
    }

    /// <summary>发一条纯文本消息。</summary>
    public async Task SendMessageAsync(string friendUuid, string conversationId, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var reference = LunarSocialProtocol.EncodeConversationReference(
            LunarUuid.Parse(friendUuid), LunarUuid.Parse(conversationId));
        var output = await CallAsync(LunarSocialProtocol.ConversationService, "SendConversationMessage",
                LunarSocialProtocol.EncodeSendMessage(reference, text), cancellationToken)
            .ConfigureAwait(false);

        var status = LunarSocialProtocol.DecodeSendMessageStatus(output);
        if (status is 0 or 1) return;

        throw new LunarSocialException(status switch
        {
            2 => "会话不存在，先打开会话再发",
            3 => "这条消息被服务端判定为不合适",
            4 => "消息太长了",
            _ => $"发送失败（状态 {status}）"
        });
    }

    #region 收包

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var (frame, closeReason) = await ReceiveFrameAsync(socket, buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (frame is null)
                {
                    if (closeReason is not null) LastCloseReason = closeReason;
                    break;
                }

                HandleFrame(frame);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException)
        {
            // 断线 / 主动关闭，交给外层状态机处理
            if (LastCloseReason is null) LastCloseReason = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_socket, socket))
            {
                _connected = false;
                FailAllPending("连接已断开" + (LastCloseReason is null ? "" : "（" + LastCloseReason + "）"));
                StateChanged?.Invoke();
            }
        }
    }

    private void HandleFrame(byte[] frame)
    {
        var message = LunarSocialProtocol.DecodeClientbound(frame);

        if (message.IsRpc)
        {
            TaskCompletionSource<byte[]>? waiter;
            lock (_pendingLock)
            {
                if (!_pending.Remove(message.RequestId!, out waiter)) waiter = null;
            }

            waiter?.TrySetResult(message.Output ?? []);
            return;
        }

        if (message.PushTypeUrl is null || message.PushPayload is null) return;

        switch (message.PushTypeUrl)
        {
            case "lunarclient.websocket.conversation.v1.ConversationMessagePush":
            {
                var (conversationId, _, chatMessage) =
                    LunarSocialProtocol.DecodeMessagePush(message.PushPayload, _selfUuid.ToString());
                if (chatMessage is not null && conversationId.Length > 0)
                    MessageReceived?.Invoke(conversationId, chatMessage);
                break;
            }
            case "lunarclient.websocket.friend.v1.FriendStatusPush":
            case "lunarclient.websocket.friend.v1.FriendRequestReceivedPush":
            case "lunarclient.websocket.friend.v1.FriendRequestAcceptedPush":
            case "lunarclient.websocket.friend.v1.FriendRemovedYouPush":
                _ = RefreshFriendsAsync();
                break;
        }
    }

    private async Task RefreshFriendsAsync()
    {
        try
        {
            await LoadFriendsAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LunarSocialException or OperationCanceledException or ObjectDisposedException)
        {
            // 好友列表刷不出来不值得断连接，等下一次推送
        }
    }

    #endregion

    #region 发包

    private async Task<byte[]> CallAsync(string service, string method, byte[] input,
        CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
            throw new LunarSocialException(Lang.Text("Lunar.Social.NeedConnect"));

        var requestId = Interlocked.Increment(ref _requestCounter).ToString();
        var waiter = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock) _pending[requestId] = waiter;

        try
        {
            var frame = LunarSocialProtocol.EncodeRpcRequest(requestId, service, method, input);
            await SendRawAsync(socket, frame, cancellationToken).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            timeout.CancelAfter(RpcTimeout);
            await using var registration = timeout.Token.Register(() => waiter.TrySetCanceled()).ConfigureAwait(false);
            return await waiter.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new LunarSocialException(Lang.Text("Lunar.Social.NeedConnect"), ex);
        }
        finally
        {
            lock (_pendingLock) _pending.Remove(requestId);
        }
    }

    private async Task SendRawAsync(ClientWebSocket socket, byte[] payload, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(payload, WebSocketMessageType.Binary, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _writeGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // 连接已经释放，无所谓了
            }
        }
    }

    private static async Task<(byte[]? Frame, string? CloseReason)> ReceiveFrameAsync(ClientWebSocket socket,
        byte[] buffer, CancellationToken cancellationToken)
    {
        using var stream = new System.IO.MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return (null, $"{(int?)result.CloseStatus} {result.CloseStatusDescription}".Trim());

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return (stream.ToArray(), null);
        }
    }

    private void FailAllPending(string reason)
    {
        TaskCompletionSource<byte[]>[] waiters;
        lock (_pendingLock)
        {
            waiters = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var waiter in waiters) waiter.TrySetException(new LunarSocialException(reason));
    }

    #endregion

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        // Publish the shared task before callbacks from DisconnectAsync can re-enter disposal.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
#if NET8_0_OR_GREATER
            await _lifetime.CancelAsync().ConfigureAwait(false);
#else
            _lifetime.Cancel();
#endif
            try
            {
                await DisconnectAsync().ConfigureAwait(false);
            }
            finally
            {
                if (_receiveLoop is not null)
                {
                    try
                    {
                        await _receiveLoop.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                    {
                        // 收包循环本来就要退出
                    }
                }
            }
        }
        finally
        {
            // The receive loop can still dispatch work using these objects until it exits.
            _lifetime.Dispose();
            _writeGate.Dispose();
        }
    }
}

internal static class LunarSocialServiceLoginRetry
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    internal static async Task RunAsync(string serviceName, Func<CancellationToken, Task> login,
        Func<bool> isSocketOpen, CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        delayAsync ??= Task.Delay;

        for (var attempt = 0; attempt < RetryDelays.Length + 1; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isSocketOpen())
            {
                LogWrapper.Warn("Lunar", $"资产服务器已断开，停止 {serviceName} 服务登录重试");
                return;
            }

            try
            {
                await login(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt == RetryDelays.Length)
                {
                    LogWrapper.Error(ex, "Lunar", $"{serviceName} 服务登录重试 5 次后仍失败");
                    return;
                }

                var retryDelay = RetryDelays[attempt];
                LogWrapper.Warn(ex, "Lunar",
                    $"{serviceName} 服务登录第 {attempt + 1}/5 次失败，{retryDelay.TotalSeconds:0} 秒后重试");
                await delayAsync(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
