using System;
using OpusDotNet;

namespace SkyVoice.Core.Audio;

/// <summary>
///     Opus 编解码封装（48000Hz 单声道，20ms/帧 = 960 采样），
///     底层为 OpusDotNet（官方 libopus 封装）。
/// </summary>
public sealed class OpusCodec : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 1;
    public const int FrameSize = 960; // 20ms

    /// <summary>
    ///     编码输出缓冲上限（字节）。OpusDotNet 的 Encode 中 opusLength 参数直接决定码率
    ///     （实测 2048→365kbps/914B 帧，128→51kbps/128B 帧）。服务端 mtuSize=1024，
    ///     过高码率会使帧接近/超过 MTU 导致丢包，取 256 保持语音质量且远低于上限。
    /// </summary>
    private const int EncodeBufferSize = 256;

    private OpusEncoder? _encoder;
    private OpusDecoder? _decoder;
    // [P5] 编解码与 Dispose 互斥：防止 UDP 读线程 Decode 时 Dispose 释放原生句柄（崩溃/UB）
    private readonly object _lock = new();

    public OpusCodec()
    {
        _encoder = new OpusEncoder(Application.VoIP, SampleRate, Channels);
        _decoder = new OpusDecoder(SampleRate, Channels);
    }

    public byte[] Encode(short[] pcm)
    {
        lock (_lock)
        {
            if (_encoder is null)
            {
                throw new ObjectDisposedException(nameof(OpusCodec));
            }

            byte[] input = ShortsToBytes(pcm);
            byte[] output = new byte[EncodeBufferSize];
            // 注意：pcmLength 参数为输入 PCM 的字节数（960 samples × 2B = 1920），
            // 传采样数会导致只编码半帧（10ms），语音变速/内容残缺
            int length = _encoder.Encode(input, input.Length, output, output.Length);
            return output[..length];
        }
    }

    /// <summary>解码 Opus 数据为 short PCM；空数据走 PLC（丢包隐藏）或返回 null。</summary>
    public short[]? Decode(byte[]? opusData)
    {
        lock (_lock)
        {
            if (_decoder is null)
            {
                throw new ObjectDisposedException(nameof(OpusCodec));
            }

            byte[] output = new byte[FrameSize * 2];
            int bytesDecoded;
            try
            {
                if (opusData is null || opusData.Length == 0)
                {
                    // PLC：-1 表示丢包，解码器输出一帧静音/预测帧
                    bytesDecoded = _decoder.Decode(null, -1, output, output.Length);
                }
                else
                {
                    // 注意：opusLength 参数为 Opus 压缩数据的实际字节数，
                    // 传 FrameSize(960) 会在帧长度小于 960 时抛 ArgumentOutOfRangeException
                    bytesDecoded = _decoder.Decode(opusData, opusData.Length, output, output.Length);
                }
            }
            catch (Exception)
            {
                return null;
            }

            if (bytesDecoded <= 0)
            {
                return null;
            }

            // 返回值为解码后的字节数（960 samples × 2B = 1920）
            var result = new short[bytesDecoded / 2];
            Buffer.BlockCopy(output, 0, result, 0, bytesDecoded);
            return result;
        }
    }

    /// <summary>句子结束/编码器重置（新建解码器，清空 PLC 状态）。</summary>
    public void ResetDecoder()
    {
        lock (_lock)
        {
            _decoder?.Dispose();
            _decoder = new OpusDecoder(SampleRate, Channels);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _encoder?.Dispose();
            _encoder = null;
            _decoder?.Dispose();
            _decoder = null;
        }
    }

    public static byte[] ShortsToBytes(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
