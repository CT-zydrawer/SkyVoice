using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SkyVoice.Core.Protocol;

namespace SkyVoice.Core.Net;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Authenticating,
    Connected,
    Reconnecting,
}

/// <summary>
///     UDP 语音连接：认证 → 连接校验 → 心跳/超时检测，状态机与原版
///     <c>ClientVoicechatConnection</c> 一致：
///     <list type="bullet">
///         <item>未认证：每秒发送 AuthenticatePacket，直到 AuthenticateAckPacket；</item>
///         <item>已认证未连接：每秒发送 ConnectionCheckPacket，直到 ConnectionCheckAckPacket；</item>
///         <item>已连接：收到 KeepAlivePacket 即回执，超时 keepAlive×10 判定断线。</item>
///     </list>
/// </summary>
public sealed class VoiceChatConnection : IDisposable
{
    private static readonly TimeSpan AuthRetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TimeoutCheckInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>[fix] 认证阶段总超时：UDP 端口不通/服务端无响应时不再无限发包</summary>
    private static readonly long AuthTimeoutTicks = TimeSpan.FromSeconds(30).Ticks;

    private readonly ConnectionConfig _config;
    private readonly object _sendLock = new();
    private readonly CancellationTokenSource _cts = new();

    private UdpClient? _udp;
    private Task? _readerTask;
    private Task? _controlTask;
    private volatile bool _authenticated;
    private volatile bool _connected;
    private long _lastKeepAliveTicks;
    private int _lostFired; // [P9] ConnectionLost 一次性触发（Interlocked 防多路径并发重复调度）

    public VoiceChatConnection(ConnectionConfig config)
    {
        _config = config;
    }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public ConnectionConfig Config => _config;

    public bool IsAuthenticated => _authenticated;

    public bool IsConnected => _connected;

    public event Action<ConnectionState>? StateChanged;

    public event Action<string>? Log;

    public event Action<SoundPacket>? SoundReceived;

    /// <summary>连接异常断开（超时/网络错误），供上层触发重连。</summary>
    public event Action<string>? ConnectionLost;

    public void LogMessage(string message)
    {
        Log?.Invoke(message);
    }

    /// <summary>
    ///     [P4/P9] 断线通知：一次性触发（多路径并发只通知一次）；
    ///     异步派发，避免在音频采集回调/ReaderLoop 栈内同步执行上层拆线逻辑（重入拆卸设备）。
    /// </summary>
    private void FireConnectionLost(string reason)
    {
        if (Interlocked.Exchange(ref _lostFired, 1) == 0)
        {
            _ = Task.Run(() => ConnectionLost?.Invoke(reason));
        }
    }

    public void Start()
    {
        if (State != ConnectionState.Disconnected)
        {
            throw new InvalidOperationException("Connection already started");
        }

        SetState(ConnectionState.Authenticating);
        _udp = new UdpClient();
        _udp.Connect(_config.ServerIp, _config.ServerPort);
        _lastKeepAliveTicks = DateTime.UtcNow.Ticks;

        _readerTask = Task.Run(() => ReaderLoop(_cts.Token));
        _controlTask = Task.Run(() => ControlLoop(_cts.Token));
        Log?.Invoke($"UDP 已连接 {_config.ServerIp}:{_config.ServerPort}，等待认证…");
    }

    /// <summary>发送任意包（加锁，线程安全）。</summary>
    public void Send(Packet packet)
    {
        UdpClient? udp = _udp;
        if (udp is null)
        {
            return;
        }

        byte[] data = new NetworkMessage(packet).WriteClient(_config.PlayerUuid, _config.Secret);
        lock (_sendLock)
        {
            try
            {
                udp.Send(data, data.Length);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (!_cts.IsCancellationRequested)
                {
                    Log?.Invoke($"发送失败: {ex.Message}");
                    // [fix] 发送失败（网络接口切换/防火墙重置后 socket 已死）→ 立即断线，
                    // 不再静默等心跳超时（期间说话全部丢失）
                    if (_connected)
                    {
                        _connected = false;
                        FireConnectionLost($"UDP 发送失败: {ex.Message}");
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp?.Dispose();
        SetState(ConnectionState.Disconnected);
    }

    private void SetState(ConnectionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    private void ReaderLoop(CancellationToken cancellationToken)
    {
        var buffer = new byte[65535];
        while (!cancellationToken.IsCancellationRequested)
        {
            byte[] data;
            try
            {
                IPEndPoint? remote = null;
                data = _udp!.Receive(ref remote);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // [fix] 非主动取消的接收中断 → 立即通知上层断线（避免静默等心跳超时）
                if (!cancellationToken.IsCancellationRequested && _connected)
                {
                    _connected = false;
                    FireConnectionLost($"UDP 接收中断: {ex.Message}");
                }

                return;
            }

            NetworkMessage? message = NetworkMessage.ReadClient(data, _config.Secret);
            if (message is null)
            {
                continue;
            }

            HandlePacket(message.Packet);
        }
    }

    private void HandlePacket(Packet packet)
    {
        switch (packet)
        {
            case AuthenticateAckPacket:
                if (!_authenticated)
                {
                    _authenticated = true;
                    Log?.Invoke("认证成功 (AuthenticateAck)，发送连接校验…");
                }

                break;
            case ConnectionCheckAckPacket:
                if (_authenticated && !_connected)
                {
                    _connected = true;
                    _lastKeepAliveTicks = DateTime.UtcNow.Ticks;
                    SetState(ConnectionState.Connected);
                    Log?.Invoke("连接成功 (ConnectionCheckAck)");
                }

                break;
            case PingPacket ping:
                Send(ping);
                break;
            case KeepAlivePacket:
                _lastKeepAliveTicks = DateTime.UtcNow.Ticks;
                Send(new KeepAlivePacket());
                break;
            case SoundPacket sound:
                SoundReceived?.Invoke(sound);
                break;
        }
    }

    private void ControlLoop(CancellationToken cancellationToken)
    {
        // 阶段一：认证 + 连接校验（失败自动重试；[fix] 总超时 30s 防无限发包）
        long authDeadline = DateTime.UtcNow.Ticks + AuthTimeoutTicks;
        while (!cancellationToken.IsCancellationRequested && !(_authenticated && _connected))
        {
            if (DateTime.UtcNow.Ticks > authDeadline)
            {
                Log?.Invoke("认证超时（30 秒），请检查服务器 UDP 端口是否放行");
                _connected = false;
                FireConnectionLost("认证超时");
                return;
            }

            try
            {
                if (!_authenticated)
                {
                    Send(new AuthenticatePacket(_config.PlayerUuid, _config.Secret));
                }
                else
                {
                    Send(new ConnectionCheckPacket());
                }
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Log?.Invoke($"发送认证包失败: {ex.Message}");
                }
            }

            if (cancellationToken.WaitHandle.WaitOne(AuthRetryInterval))
            {
                return;
            }
        }

        // 阶段二：连接成功后持续监控心跳超时
        while (!cancellationToken.IsCancellationRequested)
        {
            long keepAlive = _config.KeepAlive;
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref _lastKeepAliveTicks);
            if (last > 0 && now - last > keepAlive * 10 * TimeSpan.TicksPerMillisecond)
            {
                Log?.Invoke("心跳超时，连接丢失");
                _connected = false;
                FireConnectionLost("心跳超时");
                return;
            }

            if (cancellationToken.WaitHandle.WaitOne(TimeoutCheckInterval))
            {
                return;
            }
        }
    }
}
