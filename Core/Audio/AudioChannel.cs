using System;
using System.Collections.Generic;
using System.Linq;

namespace SkyVoice.Core.Audio;

/// <summary>
///     每个 (channelId, sender) 一个实例：Opus 解码 + 按序号排序的抖动缓冲，
///     缺失帧用 PLC 静音补偿，过旧/过多帧丢弃防卡顿。
/// </summary>
public sealed class AudioChannel : IDisposable
{
    private const int MaxBufferedFrames = 8;
    private const long MaxMissingGap = 4;
    // [v2] 自适应抖动缓冲：目标帧数在 Min~Max 之间按网络状况调整（2 帧=40ms ~ 8 帧=160ms）
    private const int MinTargetFrames = 2;
    private const long JitterThresholdTicks = 60 * TimeSpan.TicksPerMillisecond; // 到达间隔 > 60ms 视为抖动
    // [修复] 播放中短时欠载（<300ms 无新帧）用 PLC 平滑填充，避免逐帧静音导致的"说话卡顿"
    private const long PlcWindowTicks = 300 * TimeSpan.TicksPerMillisecond;

    private readonly object _lock = new();
    private readonly SortedDictionary<long, short[]> _jitter = new();
    private readonly OpusCodec _codec = new();
    private long _lastPlayedSequence = -1;
    private long _missingFrames;
    private int _targetFrames = MinTargetFrames;
    private long _lastArrivalTicks;
    private long _lastPushTicks;
    private int _underrunCount;
    private int _overflowCount;
    private bool _playing;
    private int _accumulated;

    public AudioChannel(Guid channelId, Guid sender)
    {
        ChannelId = channelId;
        Sender = sender;
    }

    public Guid ChannelId { get; }

    public Guid Sender { get; }

    public bool IsGroup { get; init; }

    /// <summary>本说话人的独立输出音量（0~2.0，混音时应用）。</summary>
    public float Volume { get; set; } = 1f;

    public void Push(long sequenceNumber, byte[] opusData)
    {
        lock (_lock)
        {
            long now = DateTime.UtcNow.Ticks;
            if (opusData.Length == 0)
            {
                // 句子结束：重置解码器（清 PLC 状态）；更新推送时间避免误判欠载
                _codec.ResetDecoder();
                _missingFrames = 0;
                _lastPushTicks = now;
                _lastArrivalTicks = 0; // [P8] 句间静音不参与抖动统计（防目标帧数单调爬升）
                return;
            }

            _lastPushTicks = now;

            if (sequenceNumber <= _lastPlayedSequence)
            {
                return; // 重复/过旧
            }

            // [v2] 到达间隔抖动大 → 提高缓冲目标（提前防御，减少后续欠载）
            if (_lastArrivalTicks > 0 && now - _lastArrivalTicks > JitterThresholdTicks && _targetFrames < MaxBufferedFrames)
            {
                _targetFrames++;
            }

            _lastArrivalTicks = now;

            short[]? pcm = _codec.Decode(opusData);
            if (pcm is null)
            {
                return;
            }

            _jitter[sequenceNumber] = pcm;
            while (_jitter.Count > MaxBufferedFrames)
            {
                long oldest = _jitter.Keys.First();
                _jitter.Remove(oldest);
                _overflowCount++;
            }

            // [v2] 频繁溢出丢帧 → 提高目标缓冲
            if (_overflowCount >= 4 && _targetFrames < MaxBufferedFrames)
            {
                _targetFrames++;
                _overflowCount = 0;
            }
        }
    }

    /// <summary>取下一帧（按序号有序）；无帧时返回 null；缺帧返回 PLC 帧。</summary>
    public short[]? Pull()
    {
        lock (_lock)
        {
            if (_missingFrames > 0)
            {
                _missingFrames--;
                _lastPlayedSequence++;
                return _codec.Decode(null) ?? new short[OpusCodec.FrameSize];
            }

            if (_jitter.Count == 0)
            {
                // [修复] 播放中短时欠载（<300ms 无新帧，如网络瞬时抖动）用 PLC 平滑填充，
                // 不推进序号（避免恢复后新帧被误判为旧帧丢弃）；超过窗口才真正静音。
                if (_playing && DateTime.UtcNow.Ticks - _lastPushTicks < PlcWindowTicks)
                {
                    return _codec.Decode(null) ?? new short[OpusCodec.FrameSize];
                }

                _underrunCount++;
                // [v2] 频繁欠载（缓冲排空）→ 降低目标缓冲，减少延迟
                if (_underrunCount >= 6 && _targetFrames > MinTargetFrames)
                {
                    _targetFrames--;
                    _underrunCount = 0;
                }

                // [P8] 排空后复位播放状态：下一句/下一突发重新走启动积累，
                // 让自适应目标帧数真正生效（否则 _playing 置位后调节逻辑成死代码）
                _playing = false;
                _accumulated = 0;
                return null;
            }

            // [v2] 启动积累：新说话人前 target 帧只积累不播放（40~160ms 防开场抖动）；
            // 一旦进入播放，只要有帧就立即出帧——不再按帧数设门槛（避免周期性静音）
            if (!_playing)
            {
                _accumulated++;
                if (_accumulated < _targetFrames)
                {
                    return null;
                }

                _playing = true;
            }

            long next = _jitter.Keys.First();
            long gap = next - _lastPlayedSequence - 1;
            if (_lastPlayedSequence >= 0 && gap > 0)
            {
                if (gap > MaxMissingGap)
                {
                    _lastPlayedSequence = next - 1; // 差距过大直接跳过
                    gap = 0;
                }
                else
                {
                    _missingFrames = gap - 1;
                    _lastPlayedSequence++;
                    return _codec.Decode(null) ?? new short[OpusCodec.FrameSize];
                }
            }

            short[] frame = _jitter[next];
            _jitter.Remove(next);
            _lastPlayedSequence = next;
            return frame;
        }
    }

    public void Dispose()
    {
        // [P1] 与 Push/Pull 互斥：防止混音线程 Pull 时释放解码器（崩溃）
        lock (_lock)
        {
            _codec.Dispose();
        }
    }
}
