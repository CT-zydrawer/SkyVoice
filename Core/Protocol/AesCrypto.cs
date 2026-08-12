using System;
using System.Security.Cryptography;

namespace SkyVoice.Core.Protocol;

/// <summary>
///     与 Simple Voice Chat 完全一致的 AES 加密：
///     AES/CBC/PKCS5Padding（.NET 中为 PKCS7），密钥为 secret UUID 的 16 字节大端原始值，
///     密文前拼接 16 字节随机 IV。
/// </summary>
public static class AesCrypto
{
    private const int IvLength = 16;

    public static byte[] Encrypt(Guid secret, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = secret.ToBigEndianBytes();
        aes.IV = RandomNumberGenerator.GetBytes(IvLength);

        byte[] plain = data.ToArray();
        using ICryptoTransform encryptor = aes.CreateEncryptor();
        byte[] encrypted = encryptor.TransformFinalBlock(plain, 0, plain.Length);

        byte[] result = new byte[IvLength + encrypted.Length];
        Buffer.BlockCopy(aes.IV, 0, result, 0, IvLength);
        Buffer.BlockCopy(encrypted, 0, result, IvLength, encrypted.Length);
        return result;
    }

    public static byte[] Decrypt(Guid secret, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < IvLength + 1)
        {
            throw new CryptographicException("Encrypted payload too short");
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = secret.ToBigEndianBytes();
        aes.IV = payload[..IvLength].ToArray();

        using ICryptoTransform decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(payload[IvLength..].ToArray(), 0, payload.Length - IvLength);
    }
}
