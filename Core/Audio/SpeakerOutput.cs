using System;
using NAudio.Wave;

namespace SkyVoice.Core.Audio;

/// <summary>
///     NAudio 扬声器输出：48000Hz 双声道 16bit，通过 BufferedWaveProvider
///     按 20ms 立体声帧写入。
/// </summary>
public sealed class SpeakerOutput : IDisposable
{
    // [P10] Start/Stop/AddFrame 互斥：防重连 Start 与设备重启任务并发产生双 WaveOutEvent 实例
    private readonly object _lock = new();
    private WaveOutEvent? _waveOut;
    private BufferedWaveProvider? _provider;

    /// <summary>[v1] 播放设备异常断开（拔音箱/驱动错误），供上层自动恢复。</summary>
    public event Action? DeviceLost;

    public void Start(int deviceNumber)
    {
        lock (_lock)
        {
            StopLocked();

            _provider = new BufferedWaveProvider(new WaveFormat(OpusCodec.SampleRate, 16, 2))
            {
                BufferDuration = TimeSpan.FromMilliseconds(600),
                DiscardOnBufferOverflow = true,
            };
            _waveOut = new WaveOutEvent
            {
                DeviceNumber = deviceNumber,
                DesiredLatency = 120,
                NumberOfBuffers = 3,
            };
            // [v1] 设备异常停止（非主动 Stop）时通知上层
            _waveOut.PlaybackStopped += (_, args) =>
            {
                if (args.Exception is not null)
                {
                    DeviceLost?.Invoke();
                }
            };
            _waveOut.Init(_provider);
            _waveOut.Play();
        }
    }

    /// <summary>写入一帧立体声 PCM（960 采样 × 2 声道，int16）。</summary>
    public void AddFrame(short[] stereo)
    {
        lock (_lock)
        {
            if (_provider is null)
            {
                return;
            }

            byte[] bytes = OpusCodec.ShortsToBytes(stereo);
            _provider.AddSamples(bytes, 0, bytes.Length);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        _waveOut?.Stop();
        _waveOut?.Dispose();
        _waveOut = null;
        _provider = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
