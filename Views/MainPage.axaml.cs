using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SkyVoice.Core;
using SkyVoice.Core.Net;
using SkyVoice.Service;

namespace SkyVoice.Views;

/// <summary>
///     主界面（Discord 式信息架构）：
///     顶栏（状态/服务器/当前群/连接控制）→ 内容区（群组面板 + 正在说话/在线玩家）
///     → 底部语音条（电平/PTT/主音量/日志）→ 日志抽屉。
///     响应式：宽屏三列，窄屏（&lt;700px，手机端）自动切换纵向布局。
/// </summary>
public partial class MainPage : UserControl
{
    private const double NarrowThreshold = 700;

    private readonly List<string> _log = new();
    private readonly Dictionary<Guid, string> _speakerLabels = new();
    private bool _wide = true;
    private double _masterVolumeBeforeMute = 1.0;
    private readonly Dictionary<Guid, double> _speakerVolumeBeforeMute = new();

    public MainPage()
    {
        InitializeComponent();

        VolumeSlider.Value = ClientService.Config.MasterVolume;
        VolumeValue.Text = $"{Math.Round(VolumeSlider.Value * 100)}%";
        ServerNameText.Text = ClientService.Config.Host;
        ClientService.Client.StateChanged += OnStateChanged;
        ClientService.Client.Log += OnLog;
        ClientService.Client.MicLevel += OnMicLevel;
        ClientService.Client.SpeakingChanged += OnSpeakingChanged;
        ClientService.Client.ChannelStarted += OnChannelStarted;
        ClientService.Client.GroupChanged += OnGroupChanged;
        ClientService.Client.GroupsUpdated += OnGroupsUpdated;
        ClientService.Client.MembersUpdated += OnMembersUpdated;
        ClientService.Client.PlayersUpdated += OnPlayersUpdated;
        ClientService.Client.PttStateChanged += OnPttStateChanged;
        SizeChanged += (_, _) => ApplyResponsive();

        // 初始占位提示（连接/刷新后被真实数据替换）
        SpeakerList.Items.Add(new TextBlock
        {
            Text = "（暂无正在说话）",
            Foreground = FindBrush("SecondaryTextBrush"),
            FontSize = 12,
            Margin = new Thickness(4, 4),
        });
        PlayerList.Items.Add(new TextBlock
        {
            Text = "（暂无玩家在线，点击上方「刷新」）",
            Foreground = FindBrush("SecondaryTextBrush"),
            FontSize = 12,
            Margin = new Thickness(4, 4),
        });

        OnStateChanged(ClientService.Client.State);
        OnGroupChanged(ClientService.Client.CurrentGroupName);
        Loaded += (_, _) =>
        {
            UpdateMicIcon(ClientService.Config.Muted);
            UpdateSpeakerIcon(ClientService.Config.MasterVolume <= 0.001);
        };
    }

    // ══════════ 响应式布局（宽屏三列 / 窄屏纵向） ══════════
    private void ApplyResponsive()
    {
        double w = Bounds.Width;
        bool wide = w >= NarrowThreshold;
        if (wide == _wide)
        {
            return;
        }

        _wide = wide;
        ContentGrid.ColumnDefinitions.Clear();
        ContentGrid.RowDefinitions.Clear();
        if (wide)
        {
            ContentGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(240)));
            ContentGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(6)));
            ContentGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
            Grid.SetRow(GroupPanel, 0);
            Grid.SetColumn(GroupPanel, 0);
            Grid.SetRow(WideSplitter, 0);
            Grid.SetColumn(WideSplitter, 1);
            WideSplitter.Width = 6;
            WideSplitter.Height = double.NaN;
            WideSplitter.ResizeDirection = GridResizeDirection.Columns;
            Grid.SetRow(RightPanel, 0);
            Grid.SetColumn(RightPanel, 2);
            // 恢复桌面端语音条细节
            MicLabel.IsVisible = MicLevelBar.IsVisible = VolumeLabel.IsVisible = VolumeSlider.IsVisible = VolumeValue.IsVisible = true;
        }
        else
        {
            ContentGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
            ContentGrid.RowDefinitions.Add(new RowDefinition(new GridLength(6)));
            ContentGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
            Grid.SetRow(GroupPanel, 0);
            Grid.SetColumn(GroupPanel, 0);
            Grid.SetRow(WideSplitter, 1);
            Grid.SetColumn(WideSplitter, 0);
            WideSplitter.Height = 6;
            WideSplitter.Width = double.NaN;
            WideSplitter.ResizeDirection = GridResizeDirection.Rows;
            Grid.SetRow(RightPanel, 2);
            Grid.SetColumn(RightPanel, 0);
            // 窄屏（手机端）：隐藏非关键控制，PTT 最大化
            MicLabel.IsVisible = MicLevelBar.IsVisible = VolumeLabel.IsVisible = VolumeSlider.IsVisible = VolumeValue.IsVisible = false;
        }
    }

    // ══════════ 顶栏：状态 ══════════
    private void OnStateChanged(ConnectionState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            StateText.Text = state switch
            {
                ConnectionState.Connecting => "获取 Secret…",
                ConnectionState.Authenticating => "认证中…",
                ConnectionState.Connected => "已连接",
                ConnectionState.Reconnecting => "重连中…",
                _ => "未连接",
            };
            StateDot.Classes.Remove("online");
            StateDot.Classes.Remove("busy");
            StateDot.Classes.Remove("reconnect");
            string cls = state switch
            {
                ConnectionState.Connected => "online",
                ConnectionState.Connecting or ConnectionState.Authenticating => "busy",
                ConnectionState.Reconnecting => "reconnect",
                _ => string.Empty,
            };
            if (!string.IsNullOrEmpty(cls))
            {
                StateDot.Classes.Add(cls);
            }
            ConnectStateText.Text = state is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Authenticating
                ? "断开"
                : "连接";
        });
    }

    // ══════════ 顶栏：当前群徽章 ══════════
    private void OnGroupChanged(string? groupName)
    {
        Dispatcher.UIThread.Post(() =>
        {
            CurrentGroupText.Text = string.IsNullOrEmpty(groupName) ? "未加群" : groupName;
            LeaveGroupBtn.IsEnabled = !string.IsNullOrEmpty(groupName);
            GroupBadge.IsVisible = !string.IsNullOrEmpty(groupName);
            GroupBadgeText.Text = $"群: {groupName}";
        });
    }

    // ══════════ 日志：提示行 + 抽屉 ══════════
    private void OnLog(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            StatusHint.Text = message;
            StatusHint.IsVisible = true;
            _log.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            while (_log.Count > 500)
            {
                _log.RemoveAt(0);
            }

            LogList.ItemsSource = null;
            LogList.ItemsSource = _log.ToArray();
            if (_log.Count > 0)
            {
                LogList.SelectedIndex = _log.Count - 1;
                LogList.ScrollIntoView(_log[^1]);
            }
        });
    }

    // ══════════ 群列表（行内 加入/删除，点选化） ══════════
    private void OnGroupsUpdated(IReadOnlyList<GroupInfo> groups)
    {
        Dispatcher.UIThread.Post(() =>
        {
            GroupList.ItemsSource = null;
            GroupList.Items.Clear();
            if (groups.Count == 0)
            {
                GroupList.Items.Add(new TextBlock
                {
                    Text = "（暂无群，点击上方「刷新」）",
                    Foreground = FindBrush("SecondaryTextBrush"),
                    FontSize = 12,
                    Margin = new Thickness(4, 4),
                });
                return;
            }

            foreach (GroupInfo g in groups)
            {
                string suffix = (g.HasPassword ? " 🔒" : string.Empty) + (g.Type != "NORMAL" ? $" [{g.Type}]" : string.Empty);
                var name = new TextBlock
                {
                    Text = g.Name + suffix,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var joinBtn = new Button
                {
                    Content = "加入",
                    Padding = new Thickness(8, 1),
                    FontSize = 11,
                    MinHeight = 26,
                };
                joinBtn.Classes.Add("primary");
                joinBtn.Click += async (_, _) => await JoinGroupWithPasswordAsync(g.Name, g.HasPassword);
                var delBtn = new Button
                {
                    Content = "删除",
                    Padding = new Thickness(8, 1),
                    FontSize = 11,
                    MinHeight = 26,
                };
                delBtn.Classes.Add("danger");
                delBtn.Click += async (_, _) => await DeleteGroupWithConfirmAsync(g.Name);
                var panel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { name, joinBtn, delBtn },
                };
                GroupList.Items.Add(panel);
            }
        });
    }

    /// <summary>加入群：有密码的群弹输入框；加入成功自动刷新群列表与成员。</summary>
    private async Task JoinGroupWithPasswordAsync(string groupName, bool hasPassword)
    {
        string password = string.Empty;
        if (hasPassword)
        {
            string? input = await ShowPasswordPromptAsync(groupName);
            if (input is null)
            {
                return; // 取消
            }

            password = input;
        }

        bool ok = await ClientService.Client.JoinGroupAsync(groupName, password);
        if (ok)
        {
            _ = ClientService.Client.RefreshGroupsAsync();
            _ = ClientService.Client.RefreshMembersAsync(groupName);
        }
        else
        {
            await ShowMessageAsync($"加入群「{groupName}」失败：{ClientService.Client.LastGroupError}");
        }
    }

    /// <summary>删除群：输入群名强确认。</summary>
    private async Task DeleteGroupWithConfirmAsync(string groupName)
    {
        try
        {
            bool confirm = await ShowDeleteConfirmAsync(groupName);
            if (!confirm)
            {
                return;
            }

            bool ok = await ClientService.Client.DeleteGroupAsync(groupName);
            if (ok)
            {
                OnLog($"群「{groupName}」已删除");
                _ = ClientService.Client.RefreshGroupsAsync();
            }
            else
            {
                await ShowMessageAsync($"删除群失败：{ClientService.Client.LastGroupError}");
            }
        }
        catch (Exception ex)
        {
            OnLog($"删除群对话框异常：{ex.Message}");
            await ShowMessageAsync($"删除群操作失败：{ex.Message}");
        }
    }

    // ══════════ 新建群 ══════════
    private async void CreateGroupBtn_Click(object? sender, RoutedEventArgs e)
    {
        string name = NewGroupNameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name))
        {
            OnLog("请输入新群名");
            return;
        }

        string type = NewGroupTypeCombo.SelectedIndex switch
        {
            1 => "OPEN",
            2 => "ISOLATED",
            _ => "NORMAL",
        };
        bool ok = await ClientService.Client.CreateGroupAsync(name, NewGroupPasswordBox.Text ?? string.Empty, type);
        if (ok)
        {
            NewGroupNameBox.Text = string.Empty;
            NewGroupPasswordBox.Text = string.Empty;
            _ = ClientService.Client.RefreshGroupsAsync();
            _ = ClientService.Client.RefreshMembersAsync(name);
        }
        else
        {
            await ShowMessageAsync($"创建群失败：{ClientService.Client.LastGroupError}");
        }
    }

    // ══════════ 群成员（说话高亮 ●） ══════════
    private void OnMembersUpdated()
    {
        Dispatcher.UIThread.Post(() =>
        {
            IReadOnlyList<GroupMember> members = ClientService.Client.CurrentMembers;
            var speaking = new HashSet<Guid>(ClientService.Client.SpeakingSnapshot);
            MemberList.ItemsSource = null;
            MemberList.Items.Clear();
            if (members.Count == 0)
            {
                MemberHint.Text = ClientService.Client.CurrentGroupName is null
                    ? "（未加群，加入群后显示成员）"
                    : "（当前群暂无活跃成员）";
                return;
            }

            MemberHint.Text = $"（当前群活跃成员，共 {members.Count} 人）";
            foreach (GroupMember m in members)
            {
                bool active = Guid.TryParse(m.Uuid, out Guid uuid) && speaking.Contains(uuid);
                var dot = new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = active ? FindBrush("StateOnlineBrush") : FindBrush("SecondaryTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                string display = string.IsNullOrEmpty(m.Name)
                    ? (m.Uuid is { Length: >= 8 } ? m.Uuid[..8] : "?")
                    : m.Name;
                var name = new TextBlock
                {
                    Text = display,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = active ? FontWeight.Bold : FontWeight.Normal,
                };
                if (active)
                {
                    name.Foreground = FindBrush("StateOnlineBrush");
                }
                MemberList.Items.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { dot, name },
                });
            }

            OnSpeakingChanged(ClientService.Client.SpeakingSnapshot);
        });
    }

    // ══════════ 正在说话（音量滑块） ══════════
    private void OnSpeakingChanged(IReadOnlyList<Guid> speakers)
    {
        Dispatcher.UIThread.Post(() =>
        {
            SpeakerList.ItemsSource = null;
            SpeakerList.Items.Clear();
            if (speakers.Count == 0)
            {
                SpeakerList.Items.Add(new TextBlock
                {
                    Text = "（暂无正在说话）",
                    Foreground = FindBrush("SecondaryTextBrush"),
                    FontSize = 12,
                    Margin = new Thickness(4, 4),
                });
                return;
            }

            foreach (Guid speaker in speakers)
            {
                string? name = ClientService.Client.GetMemberName(speaker);
                if (string.IsNullOrEmpty(name))
                {
                    name = _speakerLabels.TryGetValue(speaker, out string? existing) ? existing : $"玩家 {Short(speaker)}";
                }

                double volume = ClientService.Client.GetSpeakerVolume(speaker);
                bool isMuted = volume < 0.001;
                Geometry? micGeometry = FindGeometry(isMuted ? "IconMicOff" : "IconMic");
                var micBtn = new Button
                {
                    Classes = { "icon" },
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(3),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new PathIcon
                    {
                        Width = 14,
                        Height = 14,
                        Data = micGeometry ?? new EllipseGeometry(new Rect(0, 0, 10, 10)),
                        Foreground = FindBrush(isMuted ? "DangerBrush" : "SecondaryTextBrush") ?? Brushes.Gray,
                    },
                };
                if (isMuted)
                {
                    micBtn.Classes.Add("muted");
                }

                micBtn.Click += (_, _) =>
                {
                    double current = ClientService.Client.GetSpeakerVolume(speaker);
                    bool currentlyMuted = current < 0.001;
                    double next;
                    if (currentlyMuted)
                    {
                        _speakerVolumeBeforeMute.TryGetValue(speaker, out double saved);
                        next = saved is > 0 and <= 2 ? saved : 1.0;
                    }
                    else
                    {
                        _speakerVolumeBeforeMute[speaker] = current;
                        next = 0;
                    }

                    ClientService.Client.SetSpeakerVolume(speaker, next);
                    if (micBtn.Content is PathIcon icon)
                    {
                        icon.Data = FindGeometry(next < 0.001 ? "IconMicOff" : "IconMic");
                        icon.Foreground = FindBrush(next < 0.001 ? "DangerBrush" : "SecondaryTextBrush");
                    }

                    if (next < 0.001)
                    {
                        micBtn.Classes.Add("muted");
                    }
                    else
                    {
                        micBtn.Classes.Remove("muted");
                    }
                };

                var label = new TextBlock
                {
                    Text = name,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Width = 84,
                };
                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 2,
                    Value = volume,
                    Width = 80,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var pct = new TextBlock
                {
                    Text = $"{Math.Round(volume * 100)}%",
                    Width = 38,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = FindBrush("SecondaryTextBrush"),
                };
                slider.ValueChanged += (_, _) =>
                {
                    ClientService.Client.SetSpeakerVolume(speaker, slider.Value);
                    pct.Text = $"{Math.Round(slider.Value * 100)}%";
                    if (slider.Value >= 0.001)
                    {
                        _speakerVolumeBeforeMute[speaker] = slider.Value;
                    }

                    bool mutedNow = slider.Value < 0.001;
                    if (micBtn.Content is PathIcon icon)
                    {
                        icon.Data = FindGeometry(mutedNow ? "IconMicOff" : "IconMic");
                        icon.Foreground = FindBrush(mutedNow ? "DangerBrush" : "SecondaryTextBrush");
                    }

                    if (mutedNow)
                    {
                        micBtn.Classes.Add("muted");
                    }
                    else
                    {
                        micBtn.Classes.Remove("muted");
                    }
                };
                SpeakerList.Items.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { micBtn, label, slider, pct },
                });
            }
        });
    }

    // ══════════ 在线玩家 ══════════
    private void OnPlayersUpdated(IReadOnlyList<PlayerInfo> players)
    {
        Dispatcher.UIThread.Post(() =>
        {
            PlayerList.ItemsSource = null;
            PlayerList.Items.Clear();
            if (players.Count == 0)
            {
                PlayerList.Items.Add(new TextBlock
                {
                    Text = "（暂无玩家在线）",
                    Foreground = FindBrush("SecondaryTextBrush"),
                    FontSize = 12,
                    Margin = new Thickness(4, 4),
                });
                return;
            }

            foreach (PlayerInfo p in players)
            {
                var name = new TextBlock
                {
                    Text = p.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var tag = new Border
                {
                    Background = FindBrush("StatusBgBrush"),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(6, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "在线",
                        FontSize = 11,
                        Foreground = FindBrush("StateOnlineBrush"),
                    },
                };
                PlayerList.Items.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { name, tag },
                });
            }
        });
    }

    private void OnChannelStarted(Guid sender, string label)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _speakerLabels[sender] = $"{label} · {Short(sender)}";
        });
    }

    private static string Short(Guid guid)
    {
        string s = guid.ToString("N");
        return $"{s[..8]}…{s[^4..]}";
    }

    /// <summary>按主题资源键取画刷（支持 ThemeDictionaries 按当前主题解析）。</summary>
    private static IBrush? FindBrush(string key)
    {
        if (Application.Current?.TryFindResource(key, out object? value) == true && value is IBrush brush)
        {
            return brush;
        }

        return null;
    }

    /// <summary>按主题资源键取几何路径（图标）。</summary>
    private static Geometry? FindGeometry(string key)
    {
        if (Application.Current?.TryFindResource(key, out object? value) == true && value is Geometry geometry)
        {
            return geometry;
        }

        return null;
    }

    // ══════════ 刷新按钮 ══════════
    private async void RefreshGroupsBtn_Click(object? sender, RoutedEventArgs e)
    {
        RefreshGroupsBtn.IsEnabled = false;
        try
        {
            await ClientService.Client.RefreshGroupsAsync();
        }
        finally
        {
            RefreshGroupsBtn.IsEnabled = true;
        }
    }

    private async void RefreshMembersBtn_Click(object? sender, RoutedEventArgs e)
    {
        string? group = ClientService.Client.CurrentGroupName;
        if (string.IsNullOrEmpty(group))
        {
            OnLog("当前未加入任何群组，无法刷新成员");
            return;
        }

        RefreshMembersBtn.IsEnabled = false;
        try
        {
            await ClientService.Client.RefreshMembersAsync(group);
        }
        finally
        {
            RefreshMembersBtn.IsEnabled = true;
        }
    }

    private async void RefreshPlayersBtn_Click(object? sender, RoutedEventArgs e)
    {
        RefreshPlayersBtn.IsEnabled = false;
        try
        {
            await ClientService.Client.RefreshPlayersAsync();
        }
        finally
        {
            RefreshPlayersBtn.IsEnabled = true;
        }
    }

    private async void LeaveGroupBtn_Click(object? sender, RoutedEventArgs e)
    {
        bool ok = await ClientService.Client.LeaveGroupAsync();
        if (!ok)
        {
            await ShowMessageAsync($"退出群失败：{ClientService.Client.LastGroupError}");
        }
    }

    // ══════════ 连接 / 静音 / 耳语 ══════════
    private async void ConnectBtn_Click(object? sender, RoutedEventArgs e)
    {
        ConnectionState state = ClientService.Client.State;
        if (state is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Authenticating)
        {
            ClientService.Client.Disconnect();
            return;
        }

        ConnectBtn.IsEnabled = false;
        try
        {
            await ClientService.Client.ConnectAsync();
        }
        finally
        {
            ConnectBtn.IsEnabled = true;
        }
    }

    private void MuteBtn_Click(object? sender, RoutedEventArgs e)
    {
        bool muted = MuteBtn.IsChecked == true;
        ClientService.Client.SetMuted(muted);
        MicStatusText.Text = muted ? "取消静音" : "静音";
        MicIcon.Data = muted
            ? FindGeometry("IconMicOff")
            : FindGeometry("IconMic");
        UpdateMicIcon(muted);
    }

    private void MicLabelBtn_Click(object? sender, RoutedEventArgs e)
    {
        bool muted = !(MuteBtn.IsChecked == true);
        MuteBtn.IsChecked = muted;
        ClientService.Client.SetMuted(muted);
        MicStatusText.Text = muted ? "取消静音" : "静音";
        UpdateMicIcon(muted);
    }

    private void UpdateMicIcon(bool muted)
    {
        MicLabel.Data = muted
            ? FindGeometry("IconMicOff")
            : FindGeometry("IconMic");
        if (MicLabelBtn.Classes.Contains("muted") != muted)
        {
            if (muted)
            {
                MicLabelBtn.Classes.Add("muted");
            }
            else
            {
                MicLabelBtn.Classes.Remove("muted");
            }
        }
    }

    private void VolumeLabelBtn_Click(object? sender, RoutedEventArgs e)
    {
        bool muted = VolumeSlider.Value > 0.001;
        if (muted)
        {
            _masterVolumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
            ClientService.Client.SetVolume(0);
        }
        else
        {
            double restore = _masterVolumeBeforeMute is > 0 and <= 1.5 ? _masterVolumeBeforeMute : 1.0;
            VolumeSlider.Value = restore;
            ClientService.Client.SetVolume(restore);
        }

        VolumeValue.Text = $"{Math.Round(VolumeSlider.Value * 100)}%";
        UpdateSpeakerIcon(muted);
    }

    private void UpdateSpeakerIcon(bool muted)
    {
        VolumeLabel.Data = muted
            ? FindGeometry("IconSpeakerOff")
            : FindGeometry("IconSpeaker");
        if (VolumeLabelBtn.Classes.Contains("muted") != muted)
        {
            if (muted)
            {
                VolumeLabelBtn.Classes.Add("muted");
            }
            else
            {
                VolumeLabelBtn.Classes.Remove("muted");
            }
        }
    }

    private void WhisperCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (WhisperCheck is null)
        {
            return;
        }

        ClientService.Client.SetWhisper(WhisperCheck.IsChecked == true);
    }

    // ══════════ PTT ══════════
    private void PttBtn_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ClientService.Client.SetPttHeld(true);
    }

    private void PttBtn_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        ClientService.Client.SetPttHeld(false);
    }

    private void PttBtn_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        ClientService.Client.SetPttHeld(false);
    }

    private void OnPttStateChanged(bool held)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // 按下/松开由样式类 ptt.held 呈现（见 App.axaml），避免 code-behind 硬编码颜色
            PttBtn.Classes.Set("held", held);
        });
    }

    // ══════════ 麦克风电平 / 主音量 ══════════
    private void OnMicLevel(float level)
    {
        Dispatcher.UIThread.Post(() => MicLevelBar.Value = Math.Clamp(level, 0, 1));
    }

    private void VolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (VolumeSlider is null || VolumeValue is null)
        {
            return;
        }

        ClientService.Client.SetVolume(VolumeSlider.Value);
        VolumeValue.Text = $"{Math.Round(VolumeSlider.Value * 100)}%";
        ClientService.Config.Save();
    }

    // ══════════ 分隔比例记忆 ══════════
    private void Splitter_DragCompleted(object? sender, VectorEventArgs e)
    {
        if (_wide)
        {
            double total = ContentGrid.Bounds.Width;
            if (total > 0)
            {
                ClientService.Config.SpeakerColumnRatio = ContentGrid.ColumnDefinitions[0].ActualWidth / total;
                ClientService.Config.PlayerColumnRatio = ContentGrid.ColumnDefinitions[2].ActualWidth / total;
            }
        }
        else
        {
            double total = ContentGrid.Bounds.Height;
            if (total > 0)
            {
                ClientService.Config.LivePanelRatio = ContentGrid.RowDefinitions[2].ActualHeight / total;
            }
        }

        ClientService.Config.Save();
    }

    // ══════════ 对话框 ══════════

    /// <summary>[G3] 单按钮信息对话框（群操作错误提示等）。</summary>
    private Task ShowMessageAsync(string message)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            var dialog = new Window
            {
                Title = "提示",
                Width = 380,
                Height = 160,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 16,
                    Children =
                    {
                        new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                        new Button
                        {
                            Content = "确定",
                            Width = 90,
                            Padding = new Thickness(8, 4),
                            HorizontalAlignment = HorizontalAlignment.Right,
                        },
                    },
                },
            };
            var okBtn = ((StackPanel)dialog.Content).Children[1] as Button;
            okBtn!.Click += (_, _) => { tcs.TrySetResult(); dialog.Close(); };
            dialog.Closed += (_, _) => tcs.TrySetResult();
            await dialog.ShowDialog(VisualRoot as Window ?? throw new InvalidOperationException("无宿主窗口"));
        });
        return tcs.Task;
    }

    /// <summary>加入有密码群：弹密码输入框；返回 null 表示取消。</summary>
    private Task<string?> ShowPasswordPromptAsync(string groupName)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            var input = new TextBox
            {
                PlaceholderText = $"群「{groupName}」需要密码",
                Padding = new Thickness(8, 5),
            };
            var okBtn = new Button
            {
                Content = "加入",
                Width = 90,
                Padding = new Thickness(8, 4),
                IsEnabled = false,
            };
            var cancelBtn = new Button
            {
                Content = "取消",
                Width = 90,
                Padding = new Thickness(8, 4),
            };
            input.TextChanged += (_, _) => okBtn.IsEnabled = !string.IsNullOrEmpty(input.Text);
            var dialog = new Window
            {
                Title = "输入群密码",
                Width = 360,
                Height = 170,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 14,
                    Children =
                    {
                        new TextBlock { Text = $"加入群「{groupName}」需要输入密码：", TextWrapping = TextWrapping.Wrap },
                        input,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 10,
                            Children = { cancelBtn, okBtn },
                        },
                    },
                },
            };
            cancelBtn.Click += (_, _) => { tcs.TrySetResult(null); dialog.Close(); };
            okBtn.Click += (_, _) => { tcs.TrySetResult(input.Text); dialog.Close(); };
            dialog.Closed += (_, _) => tcs.TrySetResult(null);
            await dialog.ShowDialog(VisualRoot as Window ?? throw new InvalidOperationException("无宿主窗口"));
        });
        return tcs.Task;
    }

    /// <summary>删除群强确认对话框：需输入与群名一致的文本，按钮才可点击。</summary>
    private Task<bool> ShowDeleteConfirmAsync(string groupName)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            var input = new TextBox
            {
                PlaceholderText = $"输入「{groupName}」以确认删除",
                Padding = new Thickness(8, 5),
            };
            var okBtn = new Button
            {
                Content = "确认删除",
                Width = 90,
                Padding = new Thickness(8, 4),
                IsEnabled = false,
            };
            var cancelBtn = new Button
            {
                Content = "取消",
                Width = 90,
                Padding = new Thickness(8, 4),
            };
            input.TextChanged += (_, _) =>
            {
                okBtn.IsEnabled = string.Equals(input.Text?.Trim(), groupName, StringComparison.OrdinalIgnoreCase);
            };
            var dialog = new Window
            {
                Title = "删除群（危险操作）",
                Width = 420,
                Height = 210,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 14,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"确定删除群「{groupName}」？\n群内所有成员将被移出，删除不可撤销。\n输入群名后点击「确认删除」。",
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = FindBrush("DangerBrush") ?? Brushes.Red,
                        },
                        input,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 10,
                            Children = { cancelBtn, okBtn },
                        },
                    },
                },
            };
            cancelBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
            okBtn.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
            dialog.Closed += (_, _) => tcs.TrySetResult(false);
            Window? owner = this.VisualRoot as Window ?? TopLevel.GetTopLevel(this) as Window;
            if (owner is null)
            {
                throw new InvalidOperationException("无宿主窗口");
            }

            await dialog.ShowDialog(owner);
        });
        return tcs.Task;
    }
}
