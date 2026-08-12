using System;
using NAudio.Wave;

namespace SkyVoice.Core.Audio;

/// <summary>
///     NAudio 麦克风采集：48000Hz 单声道 16bit，累积为 960 采样（20ms）帧回调。
/// </summary>
public sealed class MicCapture : IDisposable
{
    private readonly object _lock = new();
    private WaveInEvent? _waveIn;
    // [优化] 复用缓冲：避免每个回调分配新数组造成的 GC 卡顿（音频线程）
    private byte[] _pending = new byte[8192];
    private int _pendingLen;
    private readonly short[] _frameA = new short[OpusCodec.FrameSize];
    private readonly short[] _frameB = new short[OpusCodec.FrameSize];

    public event Action<short[]>? FrameReady;

    public event Action<string>? Error;

    /// <summary>[v1] 设备异常断开（拔麦/驱动错误），供上层自动恢复。</summary>
    public event Action? DeviceLost;

    public void Start(int deviceNumber)
    {
        try
        {
            lock (_lock)
            {
                StopLocked();
                _waveIn = new WaveInEvent
                {
                    DeviceNumber = deviceNumber,
                    WaveFormat = new WaveFormat(OpusCodec.SampleRate, 16, OpusCodec.Channels),
                    BufferMilliseconds = 40,
                    NumberOfBuffers = 2,
                };
                _waveIn.DataAvailable += OnDataAvailable;
                _waveIn.RecordingStopped += OnRecordingStopped;
                _waveIn.StartRecording();
            }
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex.Message);
            throw;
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
        if (_waveIn is null)
        {
            return;
        }

        _waveIn.DataAvailable -= OnDataAvailable;
        _waveIn.RecordingStopped -= OnRecordingStopped;
        try
        {
            _waveIn.StopRecording();
        }
        catch (Exception)
        {
            // 设备已移除等场景忽略
        }

        _waveIn.Dispose();
        _waveIn = null;
        _pendingLen = 0;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            Error?.Invoke(e.Exception.Message);
            // [v1] 非主动停止（设备拔出/驱动异常）→ 通知上层恢复
            DeviceLost?.Invoke();
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        const int frameBytes = OpusCodec.FrameSize * 2;
        lock (_lock)
        {
            int total = _pendingLen + e.BytesRecorded;
            if (_pending.Length < total)
            {
                Array.Resize(ref _pending, Math.Max(total, _pending.Length * 2));
            }

            Buffer.BlockCopy(e.Buffer, 0, _pending, _pendingLen, e.BytesRecorded);

            int offset = 0;
            bool useA = true;
            while (offset + frameBytes <= total)
            {
                // 轮换两块帧缓冲，避免每帧分配
                short[] frame = useA ? _frameA : _frameB;
                useA = !useA;
                Buffer.BlockCopy(_pending, offset, frame, 0, frameBytes);
                offset += frameBytes;
                FrameReady?.Invoke(frame);
            }

            _pendingLen = total - offset;
            Buffer.BlockCopy(_pending, offset, _pending, 0, _pendingLen);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
