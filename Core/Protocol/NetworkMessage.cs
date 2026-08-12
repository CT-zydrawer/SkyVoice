using System;
using System.Collections.Generic;
using System.Linq;

namespace SkyVoice.Core.Protocol;

/// <summary>
///     UDP 报文封装，与 Simple Voice Chat 2.5.26（compat 18）逐字节兼容：
///     客户端 → 服务端：0xFF + 玩家UUID(16B) + VarInt(密文长度) + AES密文
///     服务端 → 客户端：0xFF + VarInt(密文长度) + AES密文
///     密文解密后：类型字节(1B) + 包体
/// </summary>
public sealed class NetworkMessage
{
    public const byte MagicByte = 0xFF;

    private static readonly Dictionary<byte, Func<Packet>> Registry = new()
    {
        [PacketType.Mic] = () => new MicPacket(),
        [PacketType.PlayerSound] = () => new PlayerSoundPacket(),
        [PacketType.GroupSound] = () => new GroupSoundPacket(),
        [PacketType.LocationSound] = () => new LocationSoundPacket(),
        [PacketType.Authenticate] = () => new AuthenticatePacket(),
        [PacketType.AuthenticateAck] = () => new AuthenticateAckPacket(),
        [PacketType.Ping] = () => new PingPacket(),
        [PacketType.KeepAlive] = () => new KeepAlivePacket(),
        [PacketType.ConnectionCheck] = () => new ConnectionCheckPacket(),
        [PacketType.ConnectionCheckAck] = () => new ConnectionCheckAckPacket(),
    };

    private static readonly Dictionary<Type, byte> TypeById = Registry.ToDictionary(pair => pair.Value().GetType(), pair => pair.Key);

    public NetworkMessage(Packet packet)
    {
        Packet = packet;
    }

    public Packet Packet { get; }

    /// <summary>客户端发送：0xFF + 玩家UUID + VarInt长度 + 密文。</summary>
    public byte[] WriteClient(Guid playerUuid, Guid secret)
    {
        byte[] payload = WritePayload(secret);
        var buffer = new PacketBuffer(1 + 16 + payload.Length + 5);
        buffer.WriteByte(MagicByte);
        buffer.WriteGuid(playerUuid);
        buffer.WriteByteArray(payload);
        return buffer.ToArray();
    }

    /// <summary>服务端发送：0xFF + VarInt长度 + 密文。</summary>
    public byte[] WriteServer(Guid secret)
    {
        byte[] payload = WritePayload(secret);
        var buffer = new PacketBuffer(1 + payload.Length + 5);
        buffer.WriteByte(MagicByte);
        buffer.WriteByteArray(payload);
        return buffer.ToArray();
    }

    /// <summary>客户端解析服务端报文（用已知密钥）。</summary>
    public static NetworkMessage? ReadClient(ReadOnlySpan<byte> data, Guid secret)
    {
        try
        {
            PacketBuffer buffer = PacketBuffer.Wrap(data);
            if (buffer.ReadByte() != MagicByte)
            {
                return null;
            }

            return Parse(secret, buffer.ReadByteArray());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>服务端解析客户端报文（外层携带玩家 UUID，据此选密钥）。</summary>
    public static NetworkMessage? ReadServer(ReadOnlySpan<byte> data, Func<Guid, Guid?> secretResolver)
    {
        try
        {
            PacketBuffer buffer = PacketBuffer.Wrap(data);
            if (buffer.ReadByte() != MagicByte)
            {
                return null;
            }

            Guid playerUuid = buffer.ReadGuid();
            Guid? secret = secretResolver(playerUuid);
            if (secret is null)
            {
                return null;
            }

            return Parse(secret.Value, buffer.ReadByteArray());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static NetworkMessage? Parse(Guid secret, byte[] encrypted)
    {
        byte[] plain = AesCrypto.Decrypt(secret, encrypted);
        PacketBuffer buffer = PacketBuffer.Wrap(plain);
        int type = buffer.ReadByte();
        if (!Registry.TryGetValue((byte)type, out Func<Packet>? factory))
        {
            return null;
        }

        Packet packet = factory();
        packet.Read(buffer);
        return new NetworkMessage(packet);
    }

    private byte[] WritePayload(Guid secret)
    {
        var buffer = new PacketBuffer();
        byte type = GetPacketType(Packet);
        if (type == 0)
        {
            throw new ArgumentException("Unknown packet type: " + Packet.GetType().Name);
        }

        buffer.WriteByte(type);
        Packet.Write(buffer);
        return AesCrypto.Encrypt(secret, buffer.ToArray());
    }

    private static byte GetPacketType(Packet packet)
    {
        return TypeById.TryGetValue(packet.GetType(), out byte type) ? type : (byte)0;
    }
}
