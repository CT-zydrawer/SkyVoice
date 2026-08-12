using System;
using System.Text;

namespace SkyVoice.Core.Protocol;

/// <summary>
///     与 Minecraft FriendlyByteBuf 兼容的可增长大端字节缓冲。
///     实现 Simple Voice Chat 报文所需的 VarInt / UUID / byte[] / UTF-8 等读写格式。
/// </summary>
public sealed class PacketBuffer
{
    private byte[] _data;
    private int _readerIndex;
    private int _writerIndex;

    public PacketBuffer()
        : this(64)
    {
    }

    public PacketBuffer(int initialCapacity)
    {
        _data = new byte[Math.Max(initialCapacity, 16)];
    }

    private PacketBuffer(byte[] data)
    {
        _data = data;
        _writerIndex = data.Length;
    }

    public int ReadableBytes => _writerIndex - _readerIndex;

    public static PacketBuffer Wrap(ReadOnlySpan<byte> data)
    {
        return new PacketBuffer(data.ToArray());
    }

    public byte[] ToArray()
    {
        byte[] result = new byte[_writerIndex];
        Array.Copy(_data, result, _writerIndex);
        return result;
    }

    private void EnsureWritable(int bytes)
    {
        if (_writerIndex + bytes <= _data.Length)
        {
            return;
        }

        int newCapacity = Math.Max(_data.Length << 1, _writerIndex + bytes);
        Array.Resize(ref _data, newCapacity);
    }

    // ---------- 写入 ----------

    public void WriteByte(int value)
    {
        EnsureWritable(1);
        _data[_writerIndex++] = (byte)value;
    }

    public void WriteBytes(ReadOnlySpan<byte> src)
    {
        EnsureWritable(src.Length);
        src.CopyTo(_data.AsSpan(_writerIndex));
        _writerIndex += src.Length;
    }

    public void WriteVarInt(int value)
    {
        while ((value & ~0x7F) != 0)
        {
            WriteByte((value & 0x7F) | 0x80);
            value = (int)((uint)value >> 7);
        }

        WriteByte(value);
    }

    public void WriteByteArray(ReadOnlySpan<byte> bytes)
    {
        WriteVarInt(bytes.Length);
        WriteBytes(bytes);
    }

    public void WriteInt(int value)
    {
        EnsureWritable(4);
        WriteByte(value >> 24);
        WriteByte(value >> 16);
        WriteByte(value >> 8);
        WriteByte(value);
    }

    public void WriteLong(long value)
    {
        EnsureWritable(8);
        for (int i = 7; i >= 0; i--)
        {
            WriteByte((byte)(value >> (i * 8)));
        }
    }

    public void WriteDouble(double value)
    {
        WriteLong(BitConverter.DoubleToInt64Bits(value));
    }

    public void WriteFloat(float value)
    {
        WriteInt(BitConverter.SingleToInt32Bits(value));
    }

    public void WriteBoolean(bool value)
    {
        WriteByte(value ? 1 : 0);
    }

    public void WriteUtf(string value)
    {
        WriteByteArray(Encoding.UTF8.GetBytes(value));
    }

    /// <summary>
    ///     按 Java <c>UUID.getMostSignificantBits / getLeastSignificantBits</c> 大端序写出 16 字节。
    /// </summary>
    public void WriteGuid(Guid guid)
    {
        Span<byte> raw = stackalloc byte[16];
        guid.TryWriteBytes(raw);
        WriteByte(raw[3]);
        WriteByte(raw[2]);
        WriteByte(raw[1]);
        WriteByte(raw[0]);
        WriteByte(raw[5]);
        WriteByte(raw[4]);
        WriteByte(raw[7]);
        WriteByte(raw[6]);
        WriteBytes(raw[8..]);
    }

    // ---------- 读取 ----------

    public int ReadByte()
    {
        if (_readerIndex >= _writerIndex)
        {
            throw new IndexOutOfRangeException("Buffer underflow");
        }

        return _data[_readerIndex++] & 0xFF;
    }

    public byte[] ReadBytes(int length)
    {
        if (length < 0 || _readerIndex + length > _writerIndex)
        {
            throw new IndexOutOfRangeException("Buffer underflow");
        }

        byte[] result = new byte[length];
        Array.Copy(_data, _readerIndex, result, 0, length);
        _readerIndex += length;
        return result;
    }

    public int ReadVarInt()
    {
        int value = 0;
        int bytes = 0;
        int current;
        do
        {
            current = ReadByte();
            value |= (int)((uint)(current & 0x7F) << (bytes * 7));
            bytes++;
            if (bytes > 5)
            {
                throw new InvalidOperationException("VarInt too big");
            }
        }
        while ((current & 0x80) != 0);

        return value;
    }

    public byte[] ReadByteArray()
    {
        int length = ReadVarInt();
        return ReadBytes(length);
    }

    public int ReadInt()
    {
        int value = 0;
        for (int i = 0; i < 4; i++)
        {
            value = (value << 8) | ReadByte();
        }

        return value;
    }

    public long ReadLong()
    {
        long value = 0;
        for (int i = 0; i < 8; i++)
        {
            value = (value << 8) | (uint)ReadByte();
        }

        return value;
    }

    public double ReadDouble()
    {
        return BitConverter.Int64BitsToDouble(ReadLong());
    }

    public float ReadFloat()
    {
        return BitConverter.Int32BitsToSingle(ReadInt());
    }

    public bool ReadBoolean()
    {
        return ReadByte() != 0;
    }

    public string ReadUtf()
    {
        int length = ReadVarInt();
        return Encoding.UTF8.GetString(ReadBytes(length));
    }

    public Guid ReadGuid()
    {
        byte[] b = ReadBytes(16);
        Span<byte> layout = stackalloc byte[16];
        layout[0] = b[3];
        layout[1] = b[2];
        layout[2] = b[1];
        layout[3] = b[0];
        layout[4] = b[5];
        layout[5] = b[4];
        layout[6] = b[7];
        layout[7] = b[6];
        b.AsSpan(8).CopyTo(layout[8..]);
        return new Guid(layout);
    }
}
