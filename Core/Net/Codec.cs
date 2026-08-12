namespace SkyVoice.Core.Net;

/// <summary>Opus 应用模式，与服务端下发的 codec 字段一一对应。</summary>
public enum VoiceCodec
{
    Voip = 0,
    Audio = 1,
    RestrictedLowDelay = 2,
}
