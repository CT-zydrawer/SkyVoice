using System;

namespace SkyVoice.Core.Net;

/// <summary>
///     连接参数，由 HTTP /secret 响应构造（对应原版 SecretPacket 的字段）。
/// </summary>
public sealed class ConnectionConfig
{
    public required string ServerIp { get; init; }

    public required int ServerPort { get; init; }

    public required Guid PlayerUuid { get; init; }

    public required Guid Secret { get; init; }

    public required VoiceCodec Codec { get; init; }

    public required int MtuSize { get; init; }

    public required int KeepAlive { get; init; }

    public required bool GroupsEnabled { get; init; }

    public required string VoiceHost { get; init; }

    public required bool AllowRecording { get; init; }

    /// <summary>该玩家当前所在群（未加群时为 null，HTTP /secret 下发）。</summary>
    public string? GroupId { get; set; }

    public string? GroupName { get; set; }
}
