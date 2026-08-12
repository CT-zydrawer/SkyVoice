using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SkyVoice.Core.Net;
using SkyVoice.Core.Protocol;

namespace SkyVoice.Core.Audio;

/// <summary>
///     音频管道：麦克风采集 → 降噪/AGC → 双门控 VAD → Opus 编码 → MicPacket；
///     接收 SoundPacket → 抖动缓冲 → 混音 → 立体声播放。
/// </summary>
public sealed class AudioPipeline : IDisposable
{
    private readonly MicCapture _mic = new();
    private readonly SpeakerOutput _speaker = new();
    private readonly object _channelLock = new();
    private readonly Dictionary<(Guid Channel, Guid Sender), AudioChannel> _channels = new();
    private readonly Dictionary<Guid, float> _channelVolumes = new();
    private readonly SpeakingTracker _speakingTracker = new();
    private readonly Timer _mixTimer;

    private OpusCodec? _sendCodec;
    private RnnDenoiser? _denoiser;
    private Agc? _agc;
    private MicGate? _gate;
    private Action<short[]>? _micHandler;
    private long _sequence;
    private bool _talking;
    private volatile bool _stopped = true; // [P15] volatile：跨线程可见性（Stop 与采集回调并发）
    private VoiceChatConnection? _connection;
    private int _micDevice = -1;
    private int _speakerDevice = -1;
    // [修复] 混音时钟：Timer 触发仅作"检查器"，产出节奏由 Stopwatch 精确 20ms 驱动，
    // 消除线程池 Timer（~15.6ms 精度）导致的写入波动与周期性欠载（听感卡顿）
    private long _nextDueTimestamp;
    private static readonly long FrameTimestamp = Stopwatch.Frequency / 50; // 20ms
    private static readonly long CatchUpLimit = Stopwatch.Frequency / 25; // 落后超 40ms 重置节奏防雪崩

    public AudioPipeline()
    {
        _mixTimer = new Timer(_ => MixTick(), null, Timeout.Infinite, Timeout.Infinite);
        // [v1] 设备热插拔：异常断开后自动尝试恢复
        _mic.DeviceLost += () => RestartDevice("麦克风", RestartMic);
        _speaker.DeviceLost += () => RestartDevice("扬声器", RestartSpeaker);
        // [P12] 一次性订阅麦克风错误（避免每次重连重复订阅泄漏 handler）
        _mic.Error += message => _connection?.LogMessage($"麦克风错误: {message}");
    }

    public event Action<float>? MicLevel;

    public event Action<IReadOnlyList<Guid>>? SpeakingChanged
    {
        add => _speakingTracker.SpeakingChanged += value;
        remove => _speakingTracker.SpeakingChanged -= value;
    }

    public event Action<Guid, string>? ChannelStarted;

    public bool Muted { get; set; }

    public bool PttHeld { get; set; }

    public bool Whispering { get; set; }

    /// <summary>降噪强度：0 关 / 1 弱 / 2 中 / 3 强（RNNoise 干湿混合）。</summary>
    public int DenoiseLevel { get; set; } = 2;

    /// <summary>兼容旧开关：>0 等价于强度 1（弱），false 等价于 0。</summary>
    public bool DenoiseEnabled
    {
        get => DenoiseLevel > 0;
        set => DenoiseLevel = value ? Math.Max(DenoiseLevel, 1) : 0;
    }

    public bool AgcEnabled { get; set; } = true;

    /// <summary>麦克风输入增益（线性倍率，由 dB 换算；AGC 之前应用）。</summary>
    public float InputGain { get; set; } = 1f;

    public bool PttMode { get; set; }

    public double VolumeThreshold { get; set; } = 0.08;

    public double MasterVolume { get; set; } = 1.0;

    /// <summary>启动采集/播放，并绑定连接（发送路径）。</summary>
    public void Start(int micDevice, int speakerDevice, VoiceChatConnection connection, VoiceCodec codec)
    {
        Stop();

        _connection = connection;
        _micDevice = micDevice;
        _speakerDevice = speakerDevice;
        _sendCodec = new OpusCodec();
        _denoiser = new RnnDenoiser();
        _agc = new Agc();
        _gate = new MicGate(VolumeThreshold);
        _sequence = 0;
        _talking = false;
        _stopped = false;
        _nextDueTimestamp = 0; // [P1] 重置混音时钟，避免重连后一次性补出停机时长的帧

        _micHandler = frame => OnMicFrame(frame, connection);
        _mic.FrameReady += _micHandler;
        try
        {
            _mic.Start(micDevice);
        }
        catch (Exception ex)
        {
            connection.LogMessage($"麦克风启动失败: {ex.Message}");
        }

        try
        {
            // [P2] 扬声器启动失败不得杀死调用线程（UDP 读线程）：失败仅记录
            _speaker.Start(speakerDevice);
        }
        catch (Exception ex)
        {
            connection.LogMessage($"扬声器启动失败: {ex.Message}");
        }

        _mixTimer.Change(20, 20);

        if (_denoiser.IsAvailable)
        {
            connection.LogMessage("RNNoise 降噪已就绪");
        }
        else
        {
            connection.LogMessage("RNNoise 不可用，降噪已禁用（仅音量门控）");
        }
    }

    public void HandleSound(SoundPacket packet)
    {
        (Guid Channel, Guid Sender) key = (packet.ChannelId, packet.Sender);
        AudioChannel channel;
        lock (_channelLock)
        {
            if (!_channels.TryGetValue(key, out channel!))
            {
                channel = new AudioChannel(packet.ChannelId, packet.Sender)
                {
                    IsGroup = packet is GroupSoundPacket,
                    // [增益] 新说话人继承其独立音量设置（无则 1.0）
                    Volume = _channelVolumes.TryGetValue(packet.Sender, out float volume) ? volume : 1f,
                };
                _channels[key] = channel;
                ChannelStarted?.Invoke(packet.Sender, packet is GroupSoundPacket ? "群组语音" : "附近语音");
            }
        }

        channel.Push(packet.SequenceNumber, packet.Data);
        _speakingTracker.Touch(packet.Sender);
    }

    /// <summary>[增益] 设置某个说话人的独立输出音量（0~2.0），立即作用于其所有声道。</summary>
    public void SetChannelVolume(Guid sender, float volume)
    {
        lock (_channelLock)
        {
            _channelVolumes[sender] = volume;
            foreach ((Guid channel, Guid channelSender) in _channels.Keys)
            {
                if (channelSender == sender && _channels.TryGetValue((channel, channelSender), out AudioChannel? ch))
                {
                    ch.Volume = volume;
                }
            }
        }
    }

    public IReadOnlyList<Guid> GetSpeaking()
    {
        return _speakingTracker.GetSpeaking();
    }

    public void Stop()
    {
        _stopped = true;
        _mixTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (_micHandler is not null)
        {
            _mic.FrameReady -= _micHandler;
            _micHandler = null;
        }

        _mic.Stop();
        _speaker.Stop();

        lock (_channelLock)
        {
            foreach (AudioChannel channel in _channels.Values)
            {
                channel.Dispose();
            }

            _channels.Clear();
        }

        _sendCodec?.Dispose();
        _sendCodec = null;
        _denoiser?.Dispose();
        _denoiser = null;
        _agc = null;
        _gate = null;
        _connection = null;
    }

    // [v1] 设备异常断开后延迟 1 秒自动重启（设备重新插入后恢复，无需重连语音）
    private void RestartDevice(string name, Action restart)
    {
        _connection?.LogMessage($"{name}设备异常断开，1 秒后尝试恢复…");
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            if (_stopped)
            {
                return;
            }

            try
            {
                restart();
                _connection?.LogMessage($"{name}设备已恢复");
            }
            catch (Exception ex)
            {
                _connection?.LogMessage($"{name}设备恢复失败: {ex.Message}");
            }
        });
    }

    private void RestartMic()
    {
        if (_micDevice >= 0)
        {
            _mic.Start(_micDevice);
        }
    }

    private void RestartSpeaker()
    {
        if (_speakerDevice >= 0)
        {
            _speaker.Start(_speakerDevice);
        }
    }

    private void OnMicFrame(short[] frame, VoiceChatConnection connection)
    {
        // [P15] 局部快照：通过检查后 Stop 可能并发置空 _sendCodec，快照避免 NRE
        OpusCodec? sendCodec = _sendCodec;
        if (_stopped || sendCodec is null)
        {
            return;
        }

        // 电平表（VU）
        double peak = 0;
        foreach (short sample in frame)
        {
            double abs = Math.Abs(sample / 32768.0);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        MicLevel?.Invoke((float)peak);

        // 语音概率：RNNoise 可用时取真实概率（即使降噪关闭）；不可用时 null → 仅音量门控
        // [优化] 降噪按强度干湿混合：弱 0.45 / 中 0.7 / 强 1.0
        float denoiseMix = DenoiseLevel switch
        {
            1 => 0.45f,
            2 => 0.7f,
            3 => 1f,
            _ => 0f,
        };
        float? probability = _denoiser is { IsAvailable: true }
            ? (denoiseMix > 0f ? _denoiser.Process(frame, denoiseMix) : _denoiser.GetProbability(frame))
            : null;

        // [增益] 手动输入增益（dB 换算的线性倍率），降噪后、AGC 前应用
        if (InputGain > 0f && InputGain != 1f)
        {
            for (int i = 0; i < frame.Length; i++)
            {
                frame[i] = (short)Math.Clamp(frame[i] * InputGain, short.MinValue, short.MaxValue);
            }
        }

        // AGC 仅在明确说话时生效（概率 ≥ 0.5 或 RNNoise 不可用时按音量启用）
        if (AgcEnabled && _agc is not null && (probability is null || probability >= 0.5f))
        {
            frame = _agc.Process(frame);
        }

        // VAD 模式：音量门控；PTT 模式：仅按键。按住说话（PttHeld）在两种模式下都强制发送
        bool gateActive = !PttMode && _gate!.Push(frame);
        bool shouldSend = !Muted && (PttHeld || gateActive);

        if (shouldSend)
        {
            byte[] encoded = sendCodec.Encode(frame);
            long seq = Interlocked.Increment(ref _sequence) - 1;
            connection.Send(new MicPacket(encoded, Whispering, seq));
            _talking = true;
        }
        else if (_talking)
        {
            // 句子结束：发送空数据包，通知对端重置解码器
            long seq = Interlocked.Increment(ref _sequence) - 1;
            connection.Send(new MicPacket(Array.Empty<byte>(), Whispering, seq));
            sendCodec.ResetDecoder();
            _gate?.Reset();
            _talking = false;
        }
    }

    private void MixTick()
    {
        if (_stopped)
        {
            return;
        }

        // [修复] 时钟驱动：把到期的帧全部补出（每次触发最多补到落后 40ms 以内），
        // 保证写入播放器的节奏稳定在 20ms/帧，不受 Timer 抖动影响
        long now = Stopwatch.GetTimestamp();
        if (_nextDueTimestamp == 0)
        {
            _nextDueTimestamp = now;
        }

        while (now >= _nextDueTimestamp)
        {
            ProduceFrame();
            _nextDueTimestamp += FrameTimestamp;
            if (now - _nextDueTimestamp > CatchUpLimit)
            {
                _nextDueTimestamp = now; // 落后过多（GC/UI 卡顿）：放弃追赶，防雪崩
                break;
            }
        }
    }

    private void ProduceFrame()
    {
        AudioChannel[] active;
        lock (_channelLock)
        {
            active = new AudioChannel[_channels.Count];
            _channels.Values.CopyTo(active, 0);
        }

        var stereo = new short[OpusCodec.FrameSize * 2];
        float master = (float)MasterVolume;

        // [v3] 先收集本帧各声道输出：多人同说时按 1/√n 能量归一化，避免硬削波失真
        var frames = new List<(AudioChannel Channel, short[] Frame)>(active.Length);
        foreach (AudioChannel channel in active)
        {
            short[]? frame = channel.Pull();
            if (frame is not null)
            {
                frames.Add((channel, frame));
            }
        }

        float gain = master;
        if (frames.Count > 1)
        {
            gain *= (float)(1.0 / Math.Sqrt(frames.Count));
        }

        foreach ((AudioChannel channel, short[] frame) in frames)
        {
            // [增益] 每个说话人的独立音量（channel.Volume，0~2.0）
            float channelGain = channel.Volume * gain;
            for (int i = 0; i < OpusCodec.FrameSize; i++)
            {
                float sample = frame[i] * channelGain;
                stereo[i * 2] = (short)Math.Clamp(stereo[i * 2] + sample, short.MinValue, short.MaxValue);
                stereo[i * 2 + 1] = (short)Math.Clamp(stereo[i * 2 + 1] + sample, short.MinValue, short.MaxValue);
            }
        }

        _speaker.AddFrame(stereo);
    }

    public void Dispose()
    {
        Stop();
        _speakingTracker.Dispose();
        _mixTimer.Dispose();
        _mic.Dispose();
        _speaker.Dispose();
    }
}
