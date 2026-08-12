using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using SkyVoice.Core.Audio;
using SkyVoice.Core.Bridge;
using SkyVoice.Service;

namespace SkyVoice.Views;

public partial class SettingPage : UserControl
{
    private readonly IReadOnlyList<string> _inputDevices;
    private readonly IReadOnlyList<string> _outputDevices;

    public SettingPage()
    {
        InitializeComponent();

        _inputDevices = AudioDeviceUtil.GetInputDevices();
        _outputDevices = AudioDeviceUtil.GetOutputDevices();
        LoadValues();
        BridgeService.Bridge.Log += OnBridgeLog;
        UpdateBridgeUi();
    }

    private void UpdateBridgeUi()
    {
        bool running = BridgeService.Bridge.IsRunning;
        BridgeBtnText.Text = running ? "停止桥接" : "启动桥接";
        BridgeStatus.Text = running
            ? $"运行中（ws://0.0.0.0:{WebBridge.DefaultWsPort}，http://localhost:{WebBridge.DefaultHttpPort}/）"
            : "未启动";
    }

    private void OnBridgeLog(string message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            BridgeStatus.Text = message;
            UpdateBridgeUi();
        });
    }

    private void BridgeBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (BridgeService.Bridge.IsRunning)
        {
            BridgeService.Bridge.Stop();
        }
        else
        {
            BridgeService.Bridge.Start();
        }

        UpdateBridgeUi();
    }

    private void LoadValues()
    {
        SkyVoice.Core.ClientConfig config = ClientService.Config;
        HostBox.Text = config.Host;
        HttpPortBox.Text = config.HttpPort.ToString();
        TokenBox.Text = config.Token;
        PlayerNameBox.Text = config.PlayerName;
        PlayerUuidBox.Text = config.PlayerUuid?.ToString("D") ?? string.Empty;
        NicknameBox.Text = config.Nickname;

        MicCombo.ItemsSource = _inputDevices;
        MicCombo.SelectedItem = string.IsNullOrEmpty(config.MicDeviceName) ? null : _inputDevices.FirstOrDefault(d => d == config.MicDeviceName);
        SpeakerCombo.ItemsSource = _outputDevices;
        SpeakerCombo.SelectedItem = string.IsNullOrEmpty(config.SpeakerDeviceName) ? null : _outputDevices.FirstOrDefault(d => d == config.SpeakerDeviceName);

        ModeCombo.SelectedIndex = config.PttMode ? 1 : 0;
        VadSlider.Value = config.VadThreshold;
        VadValue.Text = config.VadThreshold.ToString("F2");
        DenoiseCombo.SelectedIndex = Math.Clamp(config.DenoiseLevel, 0, 3);
        InputGainSlider.Value = config.InputGainDb;
        InputGainValue.Text = $"{config.InputGainDb:F0} dB";
        AgcCheck.IsChecked = config.AgcEnabled;
        GroupNameBox.Text = config.GroupName;
        GroupPasswordBox.Text = config.GroupPassword;
        GroupTypeCombo.SelectedIndex = config.GroupType switch
        {
            "OPEN" => 1,
            "ISOLATED" => 2,
            _ => 0,
        };

        UpdateUuidHint();
    }

    private void UpdateUuidHint()
    {
        if (Guid.TryParse(PlayerUuidBox.Text, out Guid custom))
        {
            if (UuidHint is not null)
            {
                UuidHint.Text = $"将使用自定义 UUID：{custom:D}";
            }
        }
        else
        {
            string playerName = PlayerNameBox.Text?.Trim() ?? "Player";
            Guid generated = playerName.ToGuidHashAsName();
            if (UuidHint is not null)
            {
                UuidHint.Text = $"将按离线规则生成 UUID：{generated:D}";
            }
        }
    }

    private void PlayerNameBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(PlayerUuidBox.Text))
        {
            UpdateUuidHint();
        }
    }

    private void ResetUuidBtn_Click(object? sender, RoutedEventArgs e)
    {
        PlayerUuidBox.Text = string.Empty;
        UpdateUuidHint();
    }

    private void VadSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (VadValue is null)
        {
            return;
        }

        VadValue.Text = VadSlider.Value.ToString("F2");
    }

    private void InputGainSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (InputGainValue is null)
        {
            return;
        }

        InputGainValue.Text = $"{InputGainSlider.Value:F0} dB";
    }

    private void SaveBtn_Click(object? sender, RoutedEventArgs e)
    {
        SkyVoice.Core.ClientConfig config = ClientService.Config;
        config.Host = HostBox.Text?.Trim() ?? "localhost";
        config.HttpPort = int.TryParse(HttpPortBox.Text, out int port) ? port : 28888;
        config.Token = TokenBox.Text ?? string.Empty;
        config.PlayerName = PlayerNameBox.Text?.Trim() ?? "Player";
        config.PlayerUuid = Guid.TryParse(PlayerUuidBox.Text, out Guid uuid) ? uuid : null;
        config.Nickname = NicknameBox.Text?.Trim() ?? string.Empty;
        config.MicDeviceName = MicCombo.SelectedItem as string ?? string.Empty;
        config.SpeakerDeviceName = SpeakerCombo.SelectedItem as string ?? string.Empty;
        config.PttMode = ModeCombo.SelectedIndex == 1;
        config.VadThreshold = VadSlider.Value;
        config.DenoiseLevel = Math.Clamp(DenoiseCombo.SelectedIndex, 0, 3);
        config.DenoiseEnabled = config.DenoiseLevel > 0;
        config.InputGainDb = InputGainSlider.Value;
        config.AgcEnabled = AgcCheck.IsChecked == true;
        config.GroupName = GroupNameBox.Text?.Trim() ?? string.Empty;
        config.GroupPassword = GroupPasswordBox.Text ?? string.Empty;
        config.GroupType = GroupTypeCombo.SelectedIndex switch
        {
            1 => "OPEN",
            2 => "ISOLATED",
            _ => "NORMAL",
        };
        config.Save();

        ClientService.Client.ApplyPipelineSettings();
        if (UuidHint is not null)
        {
            UuidHint.Text = "设置已保存 ✓";
        }
    }
}
