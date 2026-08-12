using SkyVoice.Core;

namespace SkyVoice.Service;

/// <summary>全局单例：GUI 各页面共享同一个客户端实例。</summary>
public static class ClientService
{
    public static ClientConfig Config { get; } = ClientConfig.Load();

    public static VoiceChatClient Client { get; } = new(Config);
}
