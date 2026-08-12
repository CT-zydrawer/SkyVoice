using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SkyVoice.Core.Audio;

/// <summary>
///     说话状态跟踪：收到语音帧即标记说话，超过 1.5s 无帧熄灭（TalkCache 语义）。
/// </summary>
public sealed class SpeakingTracker : IDisposable
{
    private static readonly TimeSpan SpeakTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly object _lock = new();
    private readonly Dictionary<Guid, DateTime> _lastSeen = new();
    private readonly Timer _timer;

    public SpeakingTracker()
    {
        _timer = new Timer(_ => CheckExpired(), null, 500, 500);
    }

    public event Action<IReadOnlyList<Guid>>? SpeakingChanged;

    public void Touch(Guid sender)
    {
        bool wasEmpty;
        lock (_lock)
        {
            wasEmpty = _lastSeen.Count == 0;
            _lastSeen[sender] = DateTime.UtcNow;
        }

        if (wasEmpty)
        {
            RaiseChanged();
        }
    }

    public IReadOnlyList<Guid> GetSpeaking()
    {
        lock (_lock)
        {
            return _lastSeen.Keys.ToArray();
        }
    }

    private void CheckExpired()
    {
        bool changed = false;
        DateTime now = DateTime.UtcNow;
        lock (_lock)
        {
            foreach ((Guid sender, DateTime seen) in _lastSeen.ToArray())
            {
                if (now - seen > SpeakTimeout)
                {
                    _lastSeen.Remove(sender);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void RaiseChanged()
    {
        SpeakingChanged?.Invoke(GetSpeaking());
    }

    public void Dispose()
    {
        _timer.Dispose();
    }
}
