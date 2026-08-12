using SkyVoice.Core.Bridge;

namespace SkyVoice.Service;

/// <summary>全局单例：网页语音桥。</summary>
public static class BridgeService
{
    public static WebBridge Bridge { get; } = new();
}
