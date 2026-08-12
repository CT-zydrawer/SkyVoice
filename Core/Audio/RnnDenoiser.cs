using System;
using System.Runtime.InteropServices;
using RNNoise.NET;

namespace SkyVoice.Core.Audio;

/// <summary>
///     RNNoise 降噪封装：按 480 采样（10ms）分帧处理，返回降噪后的 PCM 与语音概率，
///     供麦克风预处理与说话检测（双门控）复用。
/// </summary>
public sealed class RnnDenoiser : IDisposable
{
    public const int FrameSize = 480;

    private readonly IntPtr _state;
    private readonly float[] _input = new float[FrameSize];
    private readonly float[] _output = new float[FrameSize];
    private readonly float[] _original = new float[FrameSize];

    public RnnDenoiser()
    {
        try
        {
            _state = Native.rnnoise_create(IntPtr.Zero);
            IsAvailable = _state != IntPtr.Zero;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            IsAvailable = false;
        }
    }

    public bool IsAvailable { get; }

    /// <summary>
    ///     处理一帧 960 采样（20ms）单声道 PCM：降噪 + 返回平均语音概率 [0,1]。
    ///     <paramref name="input" /> 会被就地替换为降噪结果。
    /// </summary>
    public unsafe float Process(short[] input)
    {
        return Process(input, 1f);
    }

    /// <summary>
    ///     处理一帧并做干湿混合：输出 = 降噪结果 × mix + 原始信号 × (1 - mix)。
    ///     mix=1 全降噪（原行为）；mix<1 保留部分原始质感（弱/中档，避免轻语音与
    ///     音乐细节被 RNNoise 吃掉）。仍返回平均语音概率 [0,1]。
    /// </summary>
    public unsafe float Process(short[] input, float mix)
    {
        if (!IsAvailable)
        {
            return EstimateProbability(input);
        }

        float total = 0f;
        for (int half = 0; half < 2; half++)
        {
            int offset = half * FrameSize;
            for (int i = 0; i < FrameSize; i++)
            {
                float sample = input[offset + i] * Native.SIGNAL_SCALE_INV;
                _input[i] = sample;
                _original[i] = sample;
            }

            fixed (float* inputPtr = _input)
            fixed (float* outputPtr = _output)
            {
                total += Native.rnnoise_process_frame(_state, outputPtr, inputPtr);
            }

            for (int i = 0; i < FrameSize; i++)
            {
                // [优化] 干湿混合：降噪结果与原始信号按 mix 比例混合
                float sample = _output[i] * Native.SIGNAL_SCALE * mix + _original[i] * Native.SIGNAL_SCALE * (1f - mix);
                sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
                input[offset + i] = (short)sample;
            }
        }

        return total / 2f;
    }

    /// <summary>只计算语音概率，不修改输入（用于降噪关闭但需要概率门控的场景）。</summary>
    public unsafe float GetProbability(short[] input)
    {
        if (!IsAvailable)
        {
            return EstimateProbability(input);
        }

        float total = 0f;
        for (int half = 0; half < 2; half++)
        {
            int offset = half * FrameSize;
            for (int i = 0; i < FrameSize; i++)
            {
                _input[i] = input[offset + i] * Native.SIGNAL_SCALE_INV;
            }

            fixed (float* inputPtr = _input)
            fixed (float* outputPtr = _output)
            {
                total += Native.rnnoise_process_frame(_state, outputPtr, inputPtr);
            }
        }

        return total / 2f;
    }

    /// <summary>无 RNNoise 时的兜底：以 RMS 归一化近似语音概率。</summary>
    public static float EstimateProbability(short[] input)
    {
        double sum = 0;
        foreach (short sample in input)
        {
            sum += (double)sample * sample;
        }

        double rms = Math.Sqrt(sum / input.Length) / short.MaxValue;
        return (float)Math.Clamp(rms * 4f, 0f, 1f);
    }

    public void Dispose()
    {
        if (_state != IntPtr.Zero)
        {
            Native.rnnoise_destroy(_state);
        }
    }
}
