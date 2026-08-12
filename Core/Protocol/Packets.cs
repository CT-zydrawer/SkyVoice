using System;

namespace SkyVoice.Core.Protocol;

/// <summary>UDP 载荷内的包类型字节（与 Simple Voice Chat compat 18 一致）。</summary>
public static class PacketType
{
    public const byte Mic = 0x01;
    public const byte PlayerSound = 0x02;
    public const byte GroupSound = 0x03;
    public const byte LocationSound = 0x04;
    public const byte Authenticate = 0x05;
    public const byte AuthenticateAck = 0x06;
    public const byte Ping = 0x07;
    public const byte KeepAlive = 0x08;
    public const byte ConnectionCheck = 0x09;
    public const byte ConnectionCheckAck = 0x0A;
}

public abstract class Packet
{
    public virtual long Ttl => 10_000L;

    public abstract void Read(PacketBuffer buffer);

    public abstract void Write(PacketBuffer buffer);
}

/// <summary>客户端 → 服务端：麦克风编码音频。<c>data</c> 长度 0 表示句子结束。</summary>
public sealed class MicPacket : Packet
{
    public MicPacket()
    {
    }

    public MicPacket(byte[] data, bool whispering, long sequenceNumber)
    {
        Data = data;
        Whispering = whispering;
        SequenceNumber = sequenceNumber;
    }

    public byte[] Data { get; set; } = Array.Empty<byte>();

    public bool Whispering { get; set; }

    public long SequenceNumber { get; set; }

    public override long Ttl => 500L;

    public override void Read(PacketBuffer buffer)
    {
        Data = buffer.ReadByteArray();
        SequenceNumber = buffer.ReadLong();
        Whispering = buffer.ReadBoolean();
    }

    public override void Write(PacketBuffer buffer)
    {
        buffer.WriteByteArray(Data);
        buffer.WriteLong(SequenceNumber);
        buffer.WriteBoolean(Whispering);
    }
}

/// <summary>声音包基类：channelId（群组/玩家 UUID）+ sender + Opus 数据 + 序号 + 可选分类。</summary>
public abstract class SoundPacket : Packet
{
    private const byte HasCategoryMask = 0x02;

    protected SoundPacket()
    {
    }

    protected SoundPacket(Guid channelId, Guid sender, byte[] data, long sequenceNumber, string? category)
    {
        ChannelId = channelId;
        Sender = sender;
        Data = data;
        SequenceNumber = sequenceNumber;
        Category = category;
    }

    public Guid ChannelId { get; set; }

    public Guid Sender { get; set; }

    public byte[] Data { get; set; } = Array.Empty<byte>();

    public long SequenceNumber { get; set; }

    public string? Category { get; set; }

    public override long Ttl => 10_000L;

    protected void ReadBase(PacketBuffer buffer)
    {
        ChannelId = buffer.ReadGuid();
        Sender = buffer.ReadGuid();
        Data = buffer.ReadByteArray();
        SequenceNumber = buffer.ReadLong();
    }

    /// <summary>读取旗标字节并解析可选 category（旗标 bit1 = has category）。</summary>
    protected void ReadFlags(PacketBuffer buffer)
    {
        int flags = buffer.ReadByte();
        if ((flags & HasCategoryMask) != 0)
        {
            Category = buffer.ReadUtf();
        }
    }

    protected void WriteBase(PacketBuffer buffer)
    {
        buffer.WriteGuid(ChannelId);
        buffer.WriteGuid(Sender);
        buffer.WriteByteArray(Data);
        buffer.WriteLong(SequenceNumber);
    }

    protected void WriteFlags(PacketBuffer buffer)
    {
        int flags = Category is null ? 0 : HasCategoryMask;
        buffer.WriteByte(flags);
        if (Category is not null)
        {
            buffer.WriteUtf(Category);
        }
    }
}

/// <summary>服务端 → 客户端：附近语音。</summary>
public sealed class PlayerSoundPacket : SoundPacket
{
    private const byte WhisperMask = 0x01;

    public PlayerSoundPacket()
    {
    }

    public PlayerSoundPacket(Guid channelId, Guid sender, byte[] data, long sequenceNumber, bool whispering, float distance, string? category)
        : base(channelId, sender, data, sequenceNumber, category)
    {
        Whispering = whispering;
        Distance = distance;
    }

    public bool Whispering { get; set; }

    public float Distance { get; set; }

    public override void Read(PacketBuffer buffer)
    {
        ReadBase(buffer);
        Distance = buffer.ReadFloat();
        int flags = buffer.ReadByte();
        Whispering = (flags & WhisperMask) != 0;
        if ((flags & 0x02) != 0)
        {
            Category = buffer.ReadUtf();
        }
    }

    public override void Write(PacketBuffer buffer)
    {
        WriteBase(buffer);
        buffer.WriteFloat(Distance);
        int flags = (Whispering ? WhisperMask : 0) | (Category is null ? 0 : 0x02);
        buffer.WriteByte(flags);
        if (Category is not null)
        {
            buffer.WriteUtf(Category);
        }
    }
}

/// <summary>服务端 → 客户端：群组语音（channelId 为群组 UUID）。</summary>
public sealed class GroupSoundPacket : SoundPacket
{
    public GroupSoundPacket()
    {
    }

    public GroupSoundPacket(Guid channelId, Guid sender, byte[] data, long sequenceNumber, string? category)
        : base(channelId, sender, data, sequenceNumber, category)
    {
    }

    public override void Read(PacketBuffer buffer)
    {
        ReadBase(buffer);
        ReadFlags(buffer);
    }

    public override void Write(PacketBuffer buffer)
    {
        WriteBase(buffer);
        WriteFlags(buffer);
    }
}

/// <summary>服务端 → 客户端：位置语音（独立客户端忽略坐标，按普通立体声播放）。</summary>
public sealed class LocationSoundPacket : SoundPacket
{
    public LocationSoundPacket()
    {
    }

    public LocationSoundPacket(Guid channelId, Guid sender, double x, double y, double z, byte[] data, long sequenceNumber, float distance, string? category)
        : base(channelId, sender, data, sequenceNumber, category)
    {
        X = x;
        Y = y;
        Z = z;
        Distance = distance;
    }

    public double X { get; set; }

    public double Y { get; set; }

    public double Z { get; set; }

    public float Distance { get; set; }

    public override void Read(PacketBuffer buffer)
    {
        ReadBase(buffer); // channelId, sender, data, seq
        X = buffer.ReadDouble();
        Y = buffer.ReadDouble();
        Z = buffer.ReadDouble();
        Distance = buffer.ReadFloat();
        ReadFlags(buffer);
    }

    public override void Write(PacketBuffer buffer)
    {
        WriteBase(buffer); // channelId, sender, data, seq
        buffer.WriteDouble(X);
        buffer.WriteDouble(Y);
        buffer.WriteDouble(Z);
        buffer.WriteFloat(Distance);
        WriteFlags(buffer);
    }
}

/// <summary>客户端 → 服务端：认证请求（玩家 UUID + 密钥）。</summary>
public sealed class AuthenticatePacket : Packet
{
    public AuthenticatePacket()
    {
    }

    public AuthenticatePacket(Guid playerUuid, Guid secret)
    {
        PlayerUuid = playerUuid;
        Secret = secret;
    }

    public Guid PlayerUuid { get; set; }

    public Guid Secret { get; set; }

    public override void Read(PacketBuffer buffer)
    {
        PlayerUuid = buffer.ReadGuid();
        Secret = buffer.ReadGuid();
    }

    public override void Write(PacketBuffer buffer)
    {
        buffer.WriteGuid(PlayerUuid);
        buffer.WriteGuid(Secret);
    }
}

/// <summary>服务端 → 客户端：认证确认（空包体）。</summary>
public sealed class AuthenticateAckPacket : Packet
{
    public override void Read(PacketBuffer buffer)
    {
    }

    public override void Write(PacketBuffer buffer)
    {
    }
}

/// <summary>双向：连通性探测（收 Ping 必原样回发）。</summary>
public sealed class PingPacket : Packet
{
    public PingPacket()
    {
    }

    public PingPacket(Guid id, long timestamp)
    {
        Id = id;
        Timestamp = timestamp;
    }

    public Guid Id { get; set; }

    public long Timestamp { get; set; }

    public override void Read(PacketBuffer buffer)
    {
        Id = buffer.ReadGuid();
        Timestamp = buffer.ReadLong();
    }

    public override void Write(PacketBuffer buffer)
    {
        buffer.WriteGuid(Id);
        buffer.WriteLong(Timestamp);
    }
}

/// <summary>双向：心跳（空包体）。</summary>
public sealed class KeepAlivePacket : Packet
{
    public override void Read(PacketBuffer buffer)
    {
    }

    public override void Write(PacketBuffer buffer)
    {
    }
}

/// <summary>客户端 → 服务端：连接校验（空包体）。</summary>
public sealed class ConnectionCheckPacket : Packet
{
    public override void Read(PacketBuffer buffer)
    {
    }

    public override void Write(PacketBuffer buffer)
    {
    }
}

/// <summary>服务端 → 客户端：连接校验确认（空包体）。</summary>
public sealed class ConnectionCheckAckPacket : Packet
{
    public override void Read(PacketBuffer buffer)
    {
    }

    public override void Write(PacketBuffer buffer)
    {
    }
}
