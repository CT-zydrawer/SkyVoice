using System;

namespace SkyVoice.Core.Bridge;

/// <summary>
///     网页语音桥门面：启动/停止 WebSocket 语音服务与网页服务。
/// </summary>
public sealed class WebBridge : IDisposable
{
    public const int DefaultWsPort = 28889;
    public const int DefaultHttpPort = 28890;

    private readonly WebBridgeServer _wsServer = new();
    private readonly HttpPageServer _httpServer = new();

    public WebBridge()
    {
        _wsServer.Log += message => Log?.Invoke(message);
        _httpServer.Log += message => Log?.Invoke(message);
    }

    public bool IsRunning { get; private set; }

    public int ConnectedSessions => _wsServer.ConnectedSessions;

    public event Action<string>? Log;

    public void Start(int wsPort = DefaultWsPort, int httpPort = DefaultHttpPort)
    {
        if (IsRunning)
        {
            return;
        }

        _wsServer.Start(wsPort);
        _httpServer.Start(httpPort);
        IsRunning = true;
        Log?.Invoke($"网页桥已启动: ws://0.0.0.0:{wsPort}  http://localhost:{httpPort}/");
    }

    public void Stop()
    {
        if (!IsRunning)
        {
            return;
        }

        _wsServer.Stop();
        _httpServer.Stop();
        IsRunning = false;
        Log?.Invoke("网页桥已停止");
    }

    public void Dispose()
    {
        Stop();
        _wsServer.Dispose();
        _httpServer.Dispose();
    }
}
