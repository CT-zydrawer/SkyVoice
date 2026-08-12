using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkyVoice.Service;

namespace SkyVoice.Core;

/// <summary>
///     连接配置持久化（JSON）。按设计文档：仅持久化服务器/token/uuid 等，
///     Secret 只存内存，不落盘。
/// </summary>
public sealed class ClientConfig
{
    private const string FileName = "config.json";

    public string Host { get; set; } = "localhost";

    public int HttpPort { get; set; } = 28888;

    public string Token { get; set; } = string.Empty;

    public string PlayerName { get; set; } = "Player";

    /// <summary>为空时由玩家名按离线模式规则推导。</summary>
    public Guid? PlayerUuid { get; set; }

    /// <summary>昵称（可选）：加入/创建群时上报，显示给群成员。</summary>
    public string Nickname { get; set; } = string.Empty;

    public string MicDeviceName { get; set; } = string.Empty;

    public string SpeakerDeviceName { get; set; } = string.Empty;

    public bool DenoiseEnabled { get; set; } = true;

    /// <summary>降噪强度：0 关 / 1 弱 / 2 中 / 3 强（RNNoise 干湿混合）。</summary>
    public int DenoiseLevel { get; set; } = 2;

    public bool AgcEnabled { get; set; } = true;

    /// <summary>麦克风输入增益（dB，-12 ~ +24，0 为原始）。AGC 为自动增益，此为手动基准。</summary>
    public double InputGainDb { get; set; }

    public bool PttMode { get; set; }

    public double VadThreshold { get; set; } = 0.015;

    public double MasterVolume { get; set; } = 1.0;

    /// <summary>每个说话人的独立输出音量（key: 玩家 UUID "D" 格式，值 0~2.0）。</summary>
    public Dictionary<string, double> SpeakerVolumes { get; set; } = new();

    /// <summary>主页面各区域折叠状态（重启后记住布局偏好）。</summary>
    public bool AudioPanelExpanded { get; set; } = true;

    public bool GroupPanelExpanded { get; set; } = true;

    public bool LivePanelExpanded { get; set; } = true;

    /// <summary>窗口尺寸/位置（关闭时保存，启动时恢复；位置 NaN 表示首次启动不移动）。</summary>
    public double WindowWidth { get; set; } = 1100;

    public double WindowHeight { get; set; } = 700;

    public double WindowLeft { get; set; } = double.NaN;

    public double WindowTop { get; set; } = double.NaN;

    /// <summary>实时面板高度占内容区比例（0~1，GridSplitter 拖动后保存）。</summary>
    public double LivePanelRatio { get; set; } = 0.42;

    /// <summary>实时面板三列宽度比例（占面板总宽）。</summary>
    public double SpeakerColumnRatio { get; set; } = 0.27;

    public double PlayerColumnRatio { get; set; } = 0.27;

    public bool Muted { get; set; }

    public bool Whisper { get; set; }

    /// <summary>连接时自动加入的群（可空，仅当非空时自动加入）。</summary>
    public string GroupName { get; set; } = string.Empty;

    public string GroupPassword { get; set; } = string.Empty;

    /// <summary>创建群时的类型：NORMAL / OPEN / ISOLATED。</summary>
    public string GroupType { get; set; } = "NORMAL";

    [JsonIgnore]
    public Guid EffectivePlayerUuid => PlayerUuid ?? PlayerName.ToGuidHashAsName();

    public static string ConfigDirectory
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SkyVoice");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDirectory, FileName);

    public static ClientConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                ClientConfig? config = JsonSerializer.Deserialize<ClientConfig>(json);
                if (config is not null)
                {
                    return config;
                }
            }
        }
        catch (Exception)
        {
            // 配置损坏时回退默认值
        }

        return new ClientConfig();
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception)
        {
            // 写入失败不影响运行
        }
    }
}
