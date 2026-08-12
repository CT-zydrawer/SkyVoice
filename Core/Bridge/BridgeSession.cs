using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SkyVoice.Core.Audio;
using SkyVoice.Core.Net;
using SkyVoice.Core.Protocol;

namespace SkyVoice.Core.Bridge;

/// <summary>
///     一个 WebSocket 连接对应一个 UDP 语音会话（离线参与者）：
///     浏览器 ↔(WS PCM)↔ 本类 ↔(Opus+UDP)↔ voicechat 服务器。
///     复用现有协议栈（HttpSecretClient / VoiceChatConnection / OpusCodec）。
///     上行 48k 全帧（1920B）；下行降采样 24k（960B）以减半带宽，与 Java 版 v2 一致。
/// </summary>
public sealed class BridgeSession : IDisposable
{
    private const int PcmFrameBytes = 1920; // 上行：960 samples × 2B (16bit LE) @48k
    private const int PcmFrameBytes24k = 960; // 下行：480 samples × 2B (16bit LE) @24k

    private readonly WebSocketConnection _connection;
    private readonly string _serverHost;
    private readonly int _httpPort;
    private readonly string _token;
    private readonly OpusCodec _codec = new();
    private readonly object _closeLock = new();

    private VoiceChatConnection? _voiceConnection;
    private long _micSequence;
    private bool _closed;

    public BridgeSession(WebSocketConnection connection, string serverHost, int httpPort, string token)
    {
        _connection = connection;
        _serverHost = serverHost;
        _httpPort = httpPort;
        _token = token;
    }

    /// <summary>解析 hello 消息并建立语音会话（取 Secret → 加入群 → UDP 认证）。</summary>
    public async Task StartAsync(JsonElement hello)
    {
        string server = GetString(hello, "server", string.Empty);
        int httpPort = GetInt(hello, "httpPort", _httpPort);
        string token = GetString(hello, "token", _token);
        string uuidStr = GetString(hello, "uuid", string.Empty);
        string group = GetString(hello, "group", string.Empty);
        string password = GetString(hello, "password", string.Empty);
        string nickname = GetString(hello, "nickname", string.Empty);

        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(token) || !Guid.TryParse(uuidStr, out Guid uuid))
        {
            SendJson("error", "缺少 server/token/uuid 或 UUID 格式不对");
            return;
        }

        _lastUuid = uuid;

        try
        {
            var http = new HttpSecretClient(server, httpPort, token);
            ConnectionConfig config = await http.FetchSecretAsync(uuid).ConfigureAwait(false);

            // [P3] 取 Secret 期间会话可能已被关闭/替换（第二次 hello 或 WS 断开）→ 中止建连
            if (IsClosed())
            {
                return;
            }

            if (!string.IsNullOrEmpty(group))
            {
                await http.JoinGroupAsync(uuid, group, password, nickname).ConfigureAwait(false);
                SendJson("log", $"已加入群: {group}");
            }
            else
            {
                SendJson("log", "未填群名——独立语音需要加入群组才能收发");
            }

            if (IsClosed())
            {
                return; // 加群期间被关闭同样中止
            }

            _voiceConnection = new VoiceChatConnection(config);
            WireConnection(_voiceConnection);
            _voiceConnection.Start();
            SendJson("status", "connecting");
        }
        catch (Exception ex)
        {
            SendJson("error", "连接失败: " + ex.Message);
        }
    }

    /// <summary>[P3] 会话是否已关闭（Close 后不再建连，防孤儿 UDP 连接泄漏）。</summary>
    private bool IsClosed()
    {
        lock (_closeLock)
        {
            return _closed;
        }
    }

    /// <summary>浏览器发来的 PCM 帧（960 samples, 16bit LE）→ Opus 编码 → UDP 发送。</summary>
    public void SendPcm(byte[] pcmBytes)
    {
        VoiceChatConnection? connection = _voiceConnection;
        if (connection is null || !connection.IsConnected)
        {
            return;
        }

        if (pcmBytes.Length != PcmFrameBytes)
        {
            return;
        }

        var pcm = new short[OpusCodec.FrameSize];
        for (int i = 0; i < OpusCodec.FrameSize; i++)
        {
            pcm[i] = (short)((pcmBytes[i * 2] & 0xFF) | (pcmBytes[i * 2 + 1] << 8));
        }

        try
        {
            byte[] encoded = _codec.Encode(pcm);
            long seq = Interlocked.Increment(ref _micSequence) - 1;
            connection.Send(new MicPacket(encoded, false, seq));
        }
        catch (Exception ex)
        {
            SendJson("log", "编码失败: " + ex.Message);
        }
    }

    public void Close(string reason)
    {
        lock (_closeLock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
        }

        _voiceConnection?.Dispose();
        _voiceConnection = null;
        SendJson("status", "disconnected");
        SendJson("log", "已断开: " + reason);

        // 通知服务端清理状态（Secret 保留）
        _ = Task.Run(async () =>
        {
            try
            {
                var http = new HttpSecretClient(_serverHost, _httpPort, _token);
                Guid uuid = _lastUuid;
                if (uuid != Guid.Empty)
                {
                    await http.DisconnectAsync(uuid).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 服务端不可达时忽略
            }
        });
    }

    public void Dispose()
    {
        Close("session disposed");
        _codec.Dispose();
    }

    private Guid _lastUuid = Guid.Empty;
    private Guid _lastSender = Guid.Empty;

    private void WireConnection(VoiceChatConnection connection)
    {
        connection.Log += message => SendJson("log", message);
        connection.StateChanged += state =>
        {
            if (state == ConnectionState.Connected)
            {
                SendJson("status", "connected");
            }
            else if (state == ConnectionState.Disconnected)
            {
                SendJson("status", "disconnected");
            }
        };
        connection.SoundReceived += OnSoundPacket;
        connection.ConnectionLost += reason =>
        {
            SendJson("log", "连接丢失: " + reason);
            Close("timeout");
        };
    }

    private void OnSoundPacket(SoundPacket packet)
    {
        try
        {
            // 发言者变化 → 通知网页显示头像/名字（与 Java 版 v2 一致）
            if (packet.Sender != _lastSender)
            {
                _lastSender = packet.Sender;
                _connection.SendText($"{{\"type\":\"speaker\",\"uuid\":\"{packet.Sender:D}\"}}");
            }

            short[]? pcm = _codec.Decode(packet.Data);
            if (pcm is null || pcm.Length != OpusCodec.FrameSize)
            {
                return;
            }

            // [opt] 降采样 48k→24k 再发网页：带宽减半（公网多人说话不拥塞）
            // [fix] 相邻两样本取平均（直接取偶数样本高频混叠有可闻杂音）
            var bytes = new byte[PcmFrameBytes24k]; // 480 samples * 2B
            for (int i = 0; i < 480; i++)
            {
                short v = (short)((pcm[i * 2] + pcm[i * 2 + 1]) / 2);
                bytes[i * 2] = (byte)(v & 0xFF);
                bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }

            _connection.SendBinary(bytes);
        }
        catch (Exception)
        {
            // 单帧解码失败忽略
        }
    }

    private void SendJson(string type, string message)
    {
        _connection.SendText($"{{\"type\":\"{type}\",\"msg\":\"{EscapeJson(message)}\"}}");
    }

    private static string EscapeJson(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }

    private static string GetString(JsonElement element, string name, string fallback)
    {
        return element.TryGetProperty(name, out JsonElement value) ? value.GetString() ?? fallback : fallback;
    }

    private static int GetInt(JsonElement element, string name, int fallback)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int result) ? result : fallback;
    }
}
