using System;

namespace SkyVoice.Core.Audio;

/// <summary>
///     说话检测：音量阈值门控 + 尾部延迟（hangover）。
///     与 release2 参考客户端（0.2.0）一致：RMS ≥ 阈值即视为说话，
///     语音概率不再作为发送门控（RNNoise 概率仅用于 AGC 决策，避免漏检）。
/// </summary>
public sealed class MicGate
{
    private const int HangoverFrames = 10; // 200ms

    private readonly double _volumeThreshold;
    private int _hangover;

    public MicGate(double volumeThreshold)
    {
        _volumeThreshold = volumeThreshold;
    }

    public bool IsActive => _hangover > 0;

    /// <summary>
    ///     推送一帧 PCM，返回本帧是否应发送（音量阈值 + 尾部延迟）。
    ///     状态从「不发送」变为「发送」时需由调用方发送停止包（空数据）。
    /// </summary>
    public bool Push(short[] audio)
    {
        bool volumeGate = Rms(audio) / short.MaxValue >= _volumeThreshold;
        bool active = volumeGate;

        if (active)
        {
            _hangover = HangoverFrames;
        }
        else if (_hangover > 0)
        {
            _hangover--;
        }

        return _hangover > 0;
    }

    public void Reset()
    {
        _hangover = 0;
    }

    private static double Rms(short[] samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }
}
