using System;

namespace SkyVoice.Core.Audio;

/// <summary>
///     自动增益控制（简化版）：跟踪平滑峰值，向目标电平收敛，限制最大增益，
///     带攻击/释放平滑，避免音量抖动。
/// </summary>
public sealed class Agc
{
    public const float TargetLevel = 0.35f;
    public const float MinGain = 1f;
    public const float MaxGain = 12f;

    private float _smoothPeak;
    private float _currentGain = 1f;

    public short[] Process(short[] input)
    {
        float peak = 0f;
        foreach (short sample in input)
        {
            float abs = Math.Abs(sample / 32768f);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        _smoothPeak += (peak - _smoothPeak) * 0.15f;
        float desired = Math.Clamp(TargetLevel / Math.Max(_smoothPeak, 1e-4f), MinGain, MaxGain);
        _currentGain += (desired - _currentGain) * 0.08f;

        var result = new short[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float sample = input[i] * _currentGain;
            result[i] = (short)Math.Clamp(sample, short.MinValue, short.MaxValue);
        }

        return result;
    }

    public void Reset()
    {
        _smoothPeak = 0f;
        _currentGain = 1f;
    }
}
