using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using SkyVoice.Core;
using SkyVoice.Core.Net;
using SkyVoice.Service;

namespace SkyVoice.Views;

public partial class MainPage : UserControl
{
    private readonly List<string> _log = new();
    private readonly Dictionary<Guid, string> _speakerLabels = new();
    private readonly List<string> _speakers = new();

    public MainPage()
    {
        InitializeComponent();

        VolumeSlider.Value = ClientService.Config.MasterVolume;
        ClientService.Client.StateChanged += OnStateChanged;
        ClientService.Client.Log += OnLog;
        ClientService.Client.MicLevel += OnMicLevel;
        ClientService.Client.SpeakingChanged += OnSpeakingChanged;
        ClientService.Client.ChannelStarted += OnChannelStarted;
        ClientService.Client.GroupChanged += OnGroupChanged;
        ClientService.Client.GroupsUpdated += OnGroupsUpdated;
        ClientService.Client.MembersUpdated += OnMembersUpdated;
        ClientService.Client.PttStateChanged += OnPttStateChanged;

        OnStateChanged(ClientService.Client.State);
        UpdatePttVisibility();
        LoadGroupFields();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdatePttVisibility();
        LoadGroupFields();
        OnGroupChanged(ClientService.Client.CurrentGroupName);
    }

    private void LoadGroupFields()
    {
        if (GroupNameBox is null)
        {
            return;
        }

        GroupNameBox.Text = ClientService.Config.GroupName;
        GroupPasswordBox.Text = ClientService.Config.GroupPassword;
        GroupTypeCombo.SelectedIndex = ClientService.Config.GroupType switch
        {
            "OPEN" => 1,
            "ISOLATED" => 2,
            _ => 0,
        };
    }

    private void OnGroupChanged(string? groupName)
    {
        Dispatcher.UIThread.Post(() =>
        {
            CurrentGroupText.Text = string.IsNullOrEmpty(groupName) ? "未加群" : groupName;
        });
    }

    private void OnGroupsUpdated(IReadOnlyList<GroupInfo> groups)
    {
        Dispatcher.UIThread.Post(() =>
        {
            GroupList.ItemsSource = groups.Count == 0 ? null : groups.ToArray();
        });
    }

    private void OnMembersUpdated()
    {
        Dispatcher.UIThread.Post(() =>
        {
            OnSpeakingChanged(ClientService.Client.SpeakingSnapshot);
        });
    }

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

    private async void JoinGroupBtn_Click(object? sender, RoutedEventArgs e)
    {
        string name = GroupNameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name))
        {
            OnLog("请先填写群名");
            return;
        }

        ClientService.Config.GroupName = name;
        ClientService.Config.GroupPassword = GroupPasswordBox.Text ?? string.Empty;
        ClientService.Config.Save();
        bool ok = await ClientService.Client.JoinGroupAsync(name, GroupPasswordBox.Text ?? string.Empty);
        if (ok)
        {
            _ = ClientService.Client.RefreshGroupsAsync();
        }
    }

    private async void CreateGroupBtn_Click(object? sender, RoutedEventArgs e)
    {
        string name = GroupNameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name))
        {
            OnLog("请先填写群名");
            return;
        }

        string type = GroupTypeCombo.SelectedIndex switch
        {
            1 => "OPEN",
            2 => "ISOLATED",
            _ => "NORMAL",
        };
        ClientService.Config.GroupName = name;
        ClientService.Config.GroupPassword = GroupPasswordBox.Text ?? string.Empty;
        ClientService.Config.GroupType = type;
        ClientService.Config.Save();
        await ClientService.Client.CreateGroupAsync(name, GroupPasswordBox.Text ?? string.Empty, type);
    }

    private async void LeaveGroupBtn_Click(object? sender, RoutedEventArgs e)
    {
        await ClientService.Client.LeaveGroupAsync();
    }

    private void GroupList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (GroupList.SelectedItem is GroupInfo group)
        {
            GroupNameBox.Text = group.Name;
            GroupHint.Text = group.HasPassword
                ? $"「{group.Name}」需要密码，请在上方密码框输入后点「加入」"
                : $"「{group.Name}」无需密码，点「加入」即可";
        }
    }

    private async void GroupList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (GroupList.SelectedItem is GroupInfo group)
        {
            GroupNameBox.Text = group.Name;
            await ClientService.Client.JoinGroupAsync(group.Name, GroupPasswordBox.Text ?? string.Empty);
        }
    }

    private void UpdatePttVisibility()
    {
        PttBtn.Content = ClientService.Config.PttMode ? "按住说话 (PTT)" : "按住说话（空格键/按住按钮，VAD 模式按住可强制发送）";
    }

    /// <summary>PTT 按下视觉反馈（变红高亮）。</summary>
    private void SetPttVisual(bool held)
    {
        PttBtn.Background = held
            ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E05555"))
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#3A4A6B"));
        PttBtn.BorderBrush = held
            ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#FF9090"))
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#7BA4F0"));
    }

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
            ConnectStateText.Text = state is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Authenticating
                ? "断开"
                : "连接";
        });
    }

    private void OnLog(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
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

    private void OnMicLevel(float level)
    {
        Dispatcher.UIThread.Post(() => MicLevelBar.Value = Math.Clamp(level, 0, 1));
    }

    private void OnSpeakingChanged(IReadOnlyList<Guid> speakers)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _speakers.Clear();
            foreach (Guid speaker in speakers)
            {
                string? name = ClientService.Client.GetMemberName(speaker);
                if (!string.IsNullOrEmpty(name))
                {
                    _speakers.Add(name);
                }
                else
                {
                    _speakers.Add(_speakerLabels.TryGetValue(speaker, out string? label) ? label : $"玩家 {Short(speaker)}");
                }
            }

            SpeakerList.ItemsSource = null;
            SpeakerList.ItemsSource = _speakers.ToArray();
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
        MicStatusText.Text = muted ? "已静音" : "静音";
        MicIcon.Data = muted 
            ? (Geometry)this.FindResource("SpeechOff")! 
            : (Geometry)this.FindResource("SpeechOn")!;
    }

    private void WhisperCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (WhisperCheck is null)
        {
            return;
        }

        ClientService.Client.SetWhisper(WhisperCheck.IsChecked == true);
    }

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
        Dispatcher.UIThread.Post(() => SetPttVisual(held));
    }

    private void VolumeSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (VolumeSlider is null)
        {
            return;
        }

        ClientService.Client.SetVolume(VolumeSlider.Value);
        ClientService.Config.Save();
    }
}
