using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SkyVoice.Core.Audio;
using SkyVoice.Core.Net;
using SkyVoice.Core.Protocol;

namespace SkyVoice.Core;

/// <summary>
///     客户端门面：编排 HTTP 取 Secret → UDP 认证 → 音频管道，
///     处理断线自动重连（带退避），GUI 只依赖本层。
/// </summary>
public sealed class VoiceChatClient : IDisposable
{
    private static readonly int[] ReconnectDelaysMs = { 5000, 10000, 20000, 30000 };

    private readonly object _lock = new();
    private VoiceChatConnection? _connection;
    private AudioPipeline? _pipeline;
    private CancellationTokenSource? _connectCts;
    private bool _userDisconnected = true;
    private int _reconnectAttempt;
    private bool _disposed;
    private bool _reconnectPending; // [P9] 重连任务去重（ConnectionLost 与 ConnectAsync 失败可能叠加触发）
    private readonly Dictionary<Guid, string> _memberNames = new();
    private readonly List<GroupMember> _currentMembers = new();
    private readonly Dictionary<Guid, float> _speakerVolumes = new();

    public VoiceChatClient(ClientConfig config)
    {
        Config = config;
        _pipeline = new AudioPipeline();
        _pipeline.MicLevel += level => MicLevel?.Invoke(level);
        _pipeline.SpeakingChanged += list => SpeakingChanged?.Invoke(list);
        _pipeline.ChannelStarted += (sender, label) => ChannelStarted?.Invoke(sender, label);
    }

    public ClientConfig Config { get; }

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public event Action<ConnectionState>? StateChanged;

    public event Action<string>? Log;

    public event Action<float>? MicLevel;

    public event Action<IReadOnlyList<Guid>>? SpeakingChanged;

    public event Action<Guid, string>? ChannelStarted;

    public event Action<string?>? GroupChanged;

    public event Action<IReadOnlyList<GroupInfo>>? GroupsUpdated;

    public event Action? MembersUpdated;

    /// <summary>在线 MC 玩家列表已刷新。</summary>
    public event Action<IReadOnlyList<PlayerInfo>>? PlayersUpdated;

    /// <summary>PTT 按住状态变化（按钮点击与空格键共用视觉反馈）。</summary>
    public event Action<bool>? PttStateChanged;

    /// <summary>当前所在群名（未加群为 null）。</summary>
    public string? CurrentGroupName { get; private set; }

    public string? CurrentGroupId { get; private set; }

    /// <summary>最近一次群操作失败的原始错误（含服务端 code/中文 error），供 UI 弹窗提示。</summary>
    public string? LastGroupError { get; private set; }

    /// <summary>群成员 UUID → 昵称映射（连接时同步，供说话者姓名显示）。</summary>
    public IReadOnlyDictionary<Guid, string> MemberNames => _memberNames;

    /// <summary>当前群成员列表（活跃成员，连接/加群/手动刷新时更新）。</summary>
    public IReadOnlyList<GroupMember> CurrentMembers => _currentMembers;

    /// <summary>当前正在说话的人（供 UI 在成员名单更新后重绘）。</summary>
    public IReadOnlyList<Guid> SpeakingSnapshot => _pipeline?.GetSpeaking() ?? Array.Empty<Guid>();

    public void ApplyPipelineSettings()
    {
        if (_pipeline is null)
        {
            return;
        }

        _pipeline.DenoiseLevel = Config.DenoiseLevel;
        _pipeline.AgcEnabled = Config.AgcEnabled;
        _pipeline.PttMode = Config.PttMode;
        _pipeline.VolumeThreshold = Config.VadThreshold;
        _pipeline.MasterVolume = Config.MasterVolume;
        _pipeline.Muted = Config.Muted;
        _pipeline.Whispering = Config.Whisper;
        // [增益] 输入增益：dB → 线性倍率
        _pipeline.InputGain = (float)Math.Pow(10, Math.Clamp(Config.InputGainDb, -12, 24) / 20.0);
        // [增益] 恢复每个说话人的独立音量
        lock (_speakerVolumes)
        {
            _speakerVolumes.Clear();
            foreach ((string key, double value) in Config.SpeakerVolumes)
            {
                if (Guid.TryParse(key, out Guid uuid))
                {
                    _speakerVolumes[uuid] = (float)Math.Clamp(value, 0, 2.0);
                    _pipeline.SetChannelVolume(uuid, (float)Math.Clamp(value, 0, 2.0));
                }
            }
        }
    }

    /// <summary>[增益] 设置麦克风输入增益（dB，-12~24；AGC 之上叠加的手动基准）。</summary>
    public void SetInputGain(double db)
    {
        Config.InputGainDb = Math.Clamp(db, -12, 24);
        if (_pipeline is not null)
        {
            _pipeline.InputGain = (float)Math.Pow(10, Config.InputGainDb / 20.0);
        }
    }

    /// <summary>[增益] 读取某个说话人的独立输出音量（0~2.0，默认 1.0）。</summary>
    public double GetSpeakerVolume(Guid speaker)
    {
        lock (_speakerVolumes)
        {
            return _speakerVolumes.TryGetValue(speaker, out float volume) ? volume : 1.0;
        }
    }

    /// <summary>[增益] 设置某个说话人的独立输出音量（0~2.0），立即生效并持久化。</summary>
    public void SetSpeakerVolume(Guid speaker, double volume)
    {
        volume = Math.Clamp(volume, 0, 2.0);
        lock (_speakerVolumes)
        {
            _speakerVolumes[speaker] = (float)volume;
            Config.SpeakerVolumes[speaker.ToString("D")] = volume;
        }

        Config.Save();
        _pipeline?.SetChannelVolume(speaker, (float)volume);
    }

    public async Task ConnectAsync()
    {
        lock (_lock)
        {
            if (State is ConnectionState.Connecting or ConnectionState.Authenticating or ConnectionState.Connected)
            {
                return;
            }

            _userDisconnected = false;
            _reconnectAttempt = 0;
            _reconnectPending = false;
            _connectCts?.Cancel();
            _connectCts = new CancellationTokenSource();
            // [P14] SetState 移入锁内：消除"守卫检查"与"状态设置"之间的并发窗口（防双建连流）
            SetState(ConnectionState.Connecting);
        }

        try
        {
            await ConnectOnceAsync().ConfigureAwait(false);
        }
        catch (GroupJoinException)
        {
            // 配置类错误（群不存在/密码错）：不自动重连，提示用户修正后手动重连
            lock (_lock)
            {
                _userDisconnected = true;
            }

            SetState(ConnectionState.Disconnected);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"连接失败: {ex.Message}");
            SetState(ConnectionState.Disconnected);
            _userDisconnected = false;
            ScheduleReconnect();
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            _userDisconnected = true;
            _connectCts?.Cancel();
        }

        StopConnection();
        SetState(ConnectionState.Disconnected);
        Log?.Invoke("已断开连接");
        _ = NotifyServerDisconnectAsync();
    }

    public void SetMuted(bool muted)
    {
        Config.Muted = muted;
        if (_pipeline is not null)
        {
            _pipeline.Muted = muted;
        }
    }

    public void SetPttHeld(bool held)
    {
        if (_pipeline is not null)
        {
            _pipeline.PttHeld = held;
        }

        PttStateChanged?.Invoke(held);
    }

    public void SetWhisper(bool whisper)
    {
        Config.Whisper = whisper;
        if (_pipeline is not null)
        {
            _pipeline.Whispering = whisper;
        }
    }

    public void SetVolume(double volume)
    {
        Config.MasterVolume = volume;
        if (_pipeline is not null)
        {
            _pipeline.MasterVolume = volume;
        }
    }

    private async Task ConnectOnceAsync()
    {
        ClientConfig config = Config;
        Guid playerUuid = config.EffectivePlayerUuid;
        Log?.Invoke($"获取 Secret: http://{config.Host}:{config.HttpPort}/secret?uuid={playerUuid:D}");

        var http = new HttpSecretClient(config.Host, config.HttpPort, config.Token);
        ConnectionConfig connectionConfig = await http.FetchSecretAsync(playerUuid, CancellationToken.None).ConfigureAwait(false);
        // [P2] 用户已断开/取消：中止后续建连（否则旧流程会继续建 UDP 连接，造成"假断开"）
        if (IsCancelled())
        {
            return;
        }

        Log?.Invoke($"Secret 获取成功，UDP {connectionConfig.ServerIp}:{connectionConfig.ServerPort}，keepAlive={connectionConfig.KeepAlive}ms");

        // 服务端记录的当前群（MC 会话或上次独立会话加入的）
        if (!string.IsNullOrEmpty(connectionConfig.GroupName))
        {
            CurrentGroupName = connectionConfig.GroupName;
            CurrentGroupId = connectionConfig.GroupId;
            Log?.Invoke($"当前群: {connectionConfig.GroupName}" + (string.IsNullOrEmpty(connectionConfig.GroupId) ? string.Empty : $" ({connectionConfig.GroupId[..Math.Min(8, connectionConfig.GroupId.Length)]})"));
            GroupChanged?.Invoke(CurrentGroupName);
        }

        // 配置了自动加入的群 → 先入群再建立 UDP 连接
        if (!string.IsNullOrEmpty(config.GroupName))
        {
            Log?.Invoke($"加入群组: {config.GroupName}");
            try
            {
                (string groupId, string groupName) = await http.JoinGroupAsync(playerUuid, config.GroupName, config.GroupPassword, config.Nickname, CancellationToken.None).ConfigureAwait(false);
                CurrentGroupId = groupId;
                CurrentGroupName = groupName;
                Log?.Invoke($"已加入群组: {groupName} (groupId={groupId})");
                GroupChanged?.Invoke(CurrentGroupName);
                await SyncMembersAsync(http, groupName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 服务端要求离线参与者必须已加群才转发 MicPacket；加群失败继续连接会导致
                // "能连上但说话没人听"，这里直接中止连接并明确报错，避免用户误以为正常。
                Log?.Invoke($"加入群组失败，中止连接: {ex.Message}");
                SetState(ConnectionState.Disconnected);
                throw new GroupJoinException($"加入群组失败: {ex.Message}");
            }
        }
        else if (string.IsNullOrEmpty(CurrentGroupName))
        {
            // 未配置自动加群且服务端无已记录群 → 无法收发群语音，给出明确警告
            Log?.Invoke("警告: 未加入任何群组，独立客户端需要加群才能收发语音。可在「连接设置」配置自动加入的群名。");
        }

        var connection = new VoiceChatConnection(connectionConfig);
        VoiceChatConnection? old;
        lock (_lock)
        {
            old = _connection;
            _connection = connection;
        }

        old?.Dispose();
        WireConnection(connection);

        // [P2] 建连前再查一次取消（JoinGroup 等耗时步骤期间用户可能已断开）
        if (IsCancelled())
        {
            lock (_lock)
            {
                if (ReferenceEquals(_connection, connection))
                {
                    _connection = null;
                }
            }

            connection.Dispose();
            return;
        }

        // 等待连接建立或失败
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<ConnectionState> handler = null!;
        handler = state =>
        {
            if (state == ConnectionState.Connected)
            {
                tcs.TrySetResult(true);
            }
            else if (state == ConnectionState.Disconnected)
            {
                tcs.TrySetResult(false);
            }
        };
        connection.StateChanged += handler;
        connection.Start();
        try
        {
            bool ok = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (!ok)
            {
                throw new InvalidOperationException("服务端拒绝认证（请检查 UUID/Secret 与服务器状态）");
            }
        }
        finally
        {
            connection.StateChanged -= handler;
            // [fix] 认证失败/超时路径必须释放 connection（UDP socket、ReaderLoop、ControlLoop），
            // 否则下次重连前旧连接仍持续发包、线程残留
            if (!connection.IsConnected)
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_connection, connection))
                    {
                        _connection = null;
                    }
                }

                connection.Dispose();
            }
        }
    }

    private void WireConnection(VoiceChatConnection connection)
    {
        connection.Log += message => Log?.Invoke(message);
        connection.StateChanged += state =>
        {
            SetState(state);
            if (state == ConnectionState.Connected)
            {
                _reconnectAttempt = 0;
                StartPipeline(connection);
            }
        };
        connection.SoundReceived += packet => _pipeline?.HandleSound(packet);
        connection.ConnectionLost += reason =>
        {
            Log?.Invoke($"连接丢失: {reason}");
            _pipeline?.Stop();
            // [fix] 立即释放 UDP 连接，避免 ConnectionLost 重复触发与资源残留（下次重连前）
            StopConnection();
            SetState(ConnectionState.Disconnected);
            ScheduleReconnect();
        };
    }

    private void StartPipeline(VoiceChatConnection connection)
    {
        ApplyPipelineSettings();
        int micDevice = AudioDeviceUtil.ResolveInputIndex(Config.MicDeviceName);
        int speakerDevice = AudioDeviceUtil.ResolveOutputIndex(Config.SpeakerDeviceName);
        _pipeline?.Start(micDevice, speakerDevice, connection, connection.Config.Codec);
        Log?.Invoke("音频管道已启动");
    }

    /// <summary>加入指定群（HTTP，独立于 UDP 连接）。</summary>
    public async Task<bool> JoinGroupAsync(string groupName, string password)
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            (string groupId, string groupNameResult) = await http.JoinGroupAsync(Config.EffectivePlayerUuid, groupName, password, Config.Nickname).ConfigureAwait(false);
            CurrentGroupId = groupId;
            CurrentGroupName = groupNameResult;
            Log?.Invoke($"已加入群组: {groupNameResult}");
            GroupChanged?.Invoke(CurrentGroupName);
            _ = SyncMembersAsync(http, groupNameResult);
            return true;
        }
        catch (Exception ex)
        {
            LastGroupError = ex.Message;
            Log?.Invoke($"加入群组失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>创建群并加入。type: NORMAL / OPEN / ISOLATED。</summary>
    public async Task<bool> CreateGroupAsync(string name, string password, string type)
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            (string groupId, string groupName, string groupType) = await http.CreateGroupAsync(Config.EffectivePlayerUuid, name, password, type, Config.Nickname).ConfigureAwait(false);
            CurrentGroupId = groupId;
            CurrentGroupName = groupName;
            Log?.Invoke($"群创建成功: {groupName} (type={groupType})");
            GroupChanged?.Invoke(CurrentGroupName);
            _ = SyncMembersAsync(http, groupName);
            _ = RefreshGroupsAsync();
            return true;
        }
        catch (Exception ex)
        {
            LastGroupError = ex.Message;
            Log?.Invoke($"创建群失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>退出当前群。</summary>
    public async Task<bool> LeaveGroupAsync()
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            await http.LeaveGroupAsync(Config.EffectivePlayerUuid).ConfigureAwait(false);
            CurrentGroupId = null;
            CurrentGroupName = null;
            // [fix] 退出群后清除自动加群配置，否则下次重连/重启会自动加回该群（行为与 UI 显示矛盾）
            Config.GroupName = string.Empty;
            Config.GroupPassword = string.Empty;
            Config.Save();
            UpdateCurrentMembers(Array.Empty<GroupMember>());
            Log?.Invoke("已退出群组（已清除自动加群配置）");
            GroupChanged?.Invoke(null);
            _ = RefreshGroupsAsync();
            return true;
        }
        catch (Exception ex)
        {
            LastGroupError = ex.Message;
            Log?.Invoke($"退出群组失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>删除指定群（所有成员移出，不可撤销）。</summary>
    public async Task<bool> DeleteGroupAsync(string groupName)
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            await http.DeleteGroupAsync(groupName).ConfigureAwait(false);
            Log?.Invoke($"群已删除: {groupName}");
            if (string.Equals(CurrentGroupName, groupName, StringComparison.OrdinalIgnoreCase))
            {
                CurrentGroupId = null;
                CurrentGroupName = null;
                UpdateCurrentMembers(Array.Empty<GroupMember>());
                GroupChanged?.Invoke(null);
            }

            _ = RefreshGroupsAsync();
            return true;
        }
        catch (Exception ex)
        {
            LastGroupError = ex.Message;
            Log?.Invoke($"删除群失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>刷新在线 MC 玩家列表。</summary>
    public async Task<IReadOnlyList<PlayerInfo>> RefreshPlayersAsync()
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            IReadOnlyList<PlayerInfo> players = await http.ListPlayersAsync().ConfigureAwait(false);
            PlayersUpdated?.Invoke(players);
            Log?.Invoke(players.Count == 0 ? "在线玩家: 无" : $"在线玩家: {string.Join("  ", players)}");
            return players;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"获取在线玩家失败: {ex.Message}");
            return Array.Empty<PlayerInfo>();
        }
    }

    /// <summary>拉取服务端群列表。</summary>
    public async Task<IReadOnlyList<GroupInfo>> RefreshGroupsAsync()
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            IReadOnlyList<GroupInfo> groups = await http.ListGroupsAsync().ConfigureAwait(false);
            GroupsUpdated?.Invoke(groups);
            Log?.Invoke(groups.Count == 0 ? "服务端暂无群" : $"服务端群列表: {string.Join("  ", groups)}");
            return groups;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"获取群列表失败: {ex.Message}");
            return Array.Empty<GroupInfo>();
        }
    }

    /// <summary>查询群成员（同时更新成员列表快照与说话人名字映射）。</summary>
    public async Task<IReadOnlyList<GroupMember>> RefreshMembersAsync(string groupName)
    {
        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            IReadOnlyList<GroupMember> members = await http.ListMembersAsync(groupName).ConfigureAwait(false);
            UpdateCurrentMembers(members);
            return members;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"查询群成员失败: {ex.Message}");
            return Array.Empty<GroupMember>();
        }
    }

    private async Task SyncMembersAsync(HttpSecretClient http, string groupName)
    {
        try
        {
            IReadOnlyList<GroupMember> members = await http.ListMembersAsync(groupName).ConfigureAwait(false);
            UpdateCurrentMembers(members);
            Log?.Invoke($"群成员: {string.Join("  ", members)}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"获取群成员失败: {ex.Message}");
        }
    }

    /// <summary>更新成员快照（列表 + 名字映射）并通知 UI。</summary>
    private void UpdateCurrentMembers(IReadOnlyList<GroupMember> members)
    {
        lock (_memberNames)
        {
            _currentMembers.Clear();
            _currentMembers.AddRange(members);
            _memberNames.Clear();
            foreach (GroupMember member in members)
            {
                if (Guid.TryParse(member.Uuid, out Guid uuid))
                {
                    _memberNames[uuid] = string.IsNullOrEmpty(member.Name) ? uuid.ToString("N")[..8] : member.Name;
                }
            }
        }

        MembersUpdated?.Invoke();
    }

    public string? GetMemberName(Guid uuid)
    {
        lock (_memberNames)
        {
            return _memberNames.TryGetValue(uuid, out string? name) ? name : null;
        }
    }

    /// <summary>通知服务端"已断开"：清理服务端连接与状态（Secret 保留）。</summary>
    public async Task NotifyServerDisconnectAsync()
    {
        if (string.IsNullOrEmpty(Config.Host))
        {
            return;
        }

        try
        {
            var http = new HttpSecretClient(Config.Host, Config.HttpPort, Config.Token);
            await http.DisconnectAsync(Config.EffectivePlayerUuid).ConfigureAwait(false);
            Log?.Invoke("已通知服务端断开");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"通知服务端断开失败: {ex.Message}");
        }
    }

    private void ScheduleReconnect()
    {
        lock (_lock)
        {
            if (_disposed || _userDisconnected || _connectCts is null || _connectCts.IsCancellationRequested)
            {
                return;
            }

            if (_reconnectPending)
            {
                return; // [P9] 已有排队的重连任务，防重复调度
            }

            _reconnectPending = true;
        }

        int delay = ReconnectDelaysMs[Math.Min(_reconnectAttempt, ReconnectDelaysMs.Length - 1)];
        _reconnectAttempt++;
        Log?.Invoke($"{delay / 1000.0:F1}s 后自动重连（第 {_reconnectAttempt} 次）…");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                // [fix] 重连醒来后必须复查用户已断开/已取消，否则"断开"后排队中的重连仍会连上
                lock (_lock)
                {
                    if (_disposed || _userDisconnected || _connectCts is null || _connectCts.IsCancellationRequested)
                    {
                        return;
                    }

                    _reconnectPending = false; // 任务开始执行 → 允许下一次失败再调度
                }

                await ConnectAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 忽略重连异常
            }
        });
    }

    private void StopConnection()
    {
        lock (_lock)
        {
            _connection?.Dispose();
            _connection = null;
        }

        _pipeline?.Stop();
    }

    /// <summary>[P2] 用户已断开/取消 → 中止进行中的建连流程。</summary>
    private bool IsCancelled()
    {
        lock (_lock)
        {
            return _disposed || _userDisconnected || _connectCts is null || _connectCts.IsCancellationRequested;
        }
    }

    private void SetState(ConnectionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        _disposed = true;
        Disconnect();
        _pipeline?.Dispose();
        _pipeline = null;
        _connectCts?.Dispose();
    }
}

/// <summary>配置类连接错误（如加群失败）：中止且不自动重连，提示用户修正配置。</summary>
public sealed class GroupJoinException : Exception
{
    public GroupJoinException(string message)
        : base(message)
    {
    }
}
