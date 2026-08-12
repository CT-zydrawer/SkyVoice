using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SkyVoice.Core.Bridge;

/// <summary>
///     基于 TCP 的 WebSocket 连接（RFC 6455）：完成握手后提供
///     文本/二进制帧收发（服务端帧不掩码，客户端帧必须掩码）。
/// </summary>
public sealed class WebSocketConnection : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxFrameSize = 4 * 1024 * 1024;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _sendLock = new();
    private readonly CancellationTokenSource _cts = new();

    private WebSocketConnection(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        // [P3] 读超时：网页断网（TCP 半开）时 60 秒无数据自动断开，防僵尸会话占用
        _stream.ReadTimeout = 60_000;
        // [P7] 写超时：对端不再读数据的半开连接，发送缓冲填满后 10 秒内报错而非永久阻塞
        _stream.WriteTimeout = 10_000;
    }

    public event Action<string>? TextReceived;

    public event Action<byte[]>? BinaryReceived;

    public event Action? Closed;

    /// <summary>
    ///     读取 HTTP 请求头并完成 WebSocket 握手；非 WebSocket 请求返回 null。
    /// </summary>
    public static async Task<WebSocketConnection?> AcceptAsync(TcpClient client, CancellationToken cancellationToken = default)
    {
        var stream = client.GetStream();
        string? key = await ReadHandshakeKeyAsync(stream, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return null;
        }

        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WsGuid)));
        string response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
        byte[] bytes = Encoding.ASCII.GetBytes(response);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return new WebSocketConnection(client);
    }

    public void Start()
    {
        _ = Task.Run(() => ReadLoop(_cts.Token));
    }

    public void SendText(string text)
    {
        SendFrame(0x1, Encoding.UTF8.GetBytes(text));
    }

    public void SendBinary(byte[] data)
    {
        SendFrame(0x2, data);
    }

    public void SendPong(byte[] payload)
    {
        SendFrame(0xA, payload);
    }

    private void SendFrame(byte opcode, byte[] payload)
    {
        lock (_sendLock)
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            var header = new List<byte> { (byte)(0x80 | opcode) };
            int len = payload.Length;
            if (len < 126)
            {
                header.Add((byte)len);
            }
            else if (len <= ushort.MaxValue)
            {
                header.Add(126);
                header.Add((byte)(len >> 8));
                header.Add((byte)len);
            }
            else
            {
                header.Add(127);
                for (int i = 7; i >= 0; i--)
                {
                    header.Add((byte)((long)len >> (i * 8)));
                }
            }

            try
            {
                _stream.Write(header.ToArray(), 0, header.Count);
                _stream.Write(payload, 0, payload.Length);
                _stream.Flush();
            }
            catch (Exception)
            {
                // 连接已断开
            }
        }
    }

    private void ReadLoop(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                byte b0 = ReadByte(cancellationToken);
                byte b1 = ReadByte(cancellationToken);
                bool fin = (b0 & 0x80) != 0;
                byte opcode = (byte)(b0 & 0x0F);
                bool masked = (b1 & 0x80) != 0;
                long length = b1 & 0x7F;
                if (length == 126)
                {
                    length = ReadUInt16(cancellationToken);
                }
                else if (length == 127)
                {
                    length = ReadInt64(cancellationToken);
                }

                if (length < 0 || length > MaxFrameSize)
                {
                    break;
                }

                byte[] mask = masked ? ReadBytes(4, cancellationToken) : Array.Empty<byte>();
                byte[] payload = ReadBytes((int)length, cancellationToken);
                if (masked)
                {
                    for (int i = 0; i < payload.Length; i++)
                    {
                        payload[i] ^= mask[i % 4];
                    }
                }

                if (!fin)
                {
                    continue; // 分片消息：本桥只发小帧，客户端分片忽略（简单兼容）
                }

                switch (opcode)
                {
                    case 0x1:
                        TextReceived?.Invoke(Encoding.UTF8.GetString(payload));
                        break;
                    case 0x2:
                        BinaryReceived?.Invoke(payload);
                        break;
                    case 0x8:
                        SendFrame(0x8, payload);
                        RaiseClosed();
                        return;
                    case 0x9:
                        SendPong(payload);
                        break;
                    case 0xA:
                        break;
                }
            }
        }
        catch (Exception)
        {
            // 连接异常，视为关闭
        }

        RaiseClosed();
    }

    private void RaiseClosed()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        Closed?.Invoke();
    }

    private byte ReadByte(CancellationToken cancellationToken)
    {
        int value = _stream.ReadByte();
        if (value < 0)
        {
            throw new EndOfStreamException();
        }

        return (byte)value;
    }

    private ushort ReadUInt16(CancellationToken cancellationToken)
    {
        byte[] bytes = ReadBytes(2, cancellationToken);
        return (ushort)((bytes[0] << 8) | bytes[1]);
    }

    private long ReadInt64(CancellationToken cancellationToken)
    {
        byte[] bytes = ReadBytes(8, cancellationToken);
        long value = 0;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    private byte[] ReadBytes(int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = _stream.Read(buffer, offset, count - offset);
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }

        return buffer;
    }

    private static async Task<string?> ReadHandshakeKeyAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new byte[1];
        while (builder.Length < 16 * 1024)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            builder.Append((char)buffer[0]);
            if (builder.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        string request = builder.ToString();
        if (!request.StartsWith("GET ", StringComparison.Ordinal) ||
            !request.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase) ||
            !request.Contains("Connection: Upgrade", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (string line in request.Split("\r\n"))
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                return line.Substring("Sec-WebSocket-Key:".Length).Trim();
            }
        }

        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _client.Close();
        }
        catch (Exception)
        {
            // 忽略
        }

        _cts.Dispose();
    }
}
