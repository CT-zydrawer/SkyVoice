using System;

namespace SkyVoice.Core.Protocol;

public static class GuidExtensions
{
    /// <summary>
    ///     将 <see cref="Guid" /> 转为 Java <c>UUID</c> 的大端 16 字节表示
    ///     （最显著位在前），用于 AES 密钥与网络序列化。
    /// </summary>
    public static byte[] ToBigEndianBytes(this Guid guid)
    {
        Span<byte> raw = stackalloc byte[16];
        guid.TryWriteBytes(raw);
        byte[] result = new byte[16];
        result[0] = raw[3];
        result[1] = raw[2];
        result[2] = raw[1];
        result[3] = raw[0];
        result[4] = raw[5];
        result[5] = raw[4];
        result[6] = raw[7];
        result[7] = raw[6];
        raw[8..].CopyTo(result.AsSpan(8));
        return result;
    }
}
