using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkyVoice.Core.Net;

/// <summary>
///     控制面客户端（HTTP-API v2）：调用服务端旁路接口
///     <c>/secret /groups /group/join /group/leave /group/create /group/members /status</c>。
///     统一响应：成功 <c>{"ok":true,...}</c>，失败 <c>{"ok":false,"code","error"}</c>。
/// </summary>
public sealed class HttpSecretClient
{
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public HttpSecretClient(string host, int httpPort, string token)
    {
        _baseUrl = $"http://{host}:{httpPort}";
        _token = token;
    }

    /// <summary>获取/复用 Secret 与连接参数（含当前所在群）。</summary>
    public async Task<ConnectionConfig> FetchSecretAsync(Guid playerUuid, CancellationToken cancellationToken = default)
    {
        JsonElement root = await GetAsync($"/secret?uuid={playerUuid:D}", cancellationToken).ConfigureAwait(false);

        Guid secret = ParseUuid(root, "secret");
        int serverPort = GetInt(root, "serverPort", 24454);
        int mtuSize = GetInt(root, "mtuSize", 1024);
        int keepAlive = GetInt(root, "keepAlive", 1000);
        string codecName = GetString(root, "codec", "VOIP");
        bool groupsEnabled = GetBool(root, "groupsEnabled", true);
        bool allowRecording = GetBool(root, "allowRecording", true);
        string voiceHost = GetString(root, "voiceHost", string.Empty);

        VoiceCodec codec = codecName.ToUpperInvariant() switch
        {
            "AUDIO" => VoiceCodec.Audio,
            "RESTRICTED_LOWDELAY" => VoiceCodec.RestrictedLowDelay,
            _ => VoiceCodec.Voip,
        };

        // 与原版 InitializationData.parseAddress 一致：voiceHost 非空时覆盖服务器地址
        string serverIp = _baseUrl.Substring("http://".Length, _baseUrl.LastIndexOf(':') - "http://".Length);
        if (!string.IsNullOrWhiteSpace(voiceHost))
        {
            ParseAddress(voiceHost, ref serverIp, ref serverPort);
        }

        return new ConnectionConfig
        {
            ServerIp = serverIp,
            ServerPort = serverPort,
            PlayerUuid = playerUuid,
            Secret = secret,
            Codec = codec,
            MtuSize = mtuSize,
            KeepAlive = keepAlive,
            GroupsEnabled = groupsEnabled,
            VoiceHost = voiceHost,
            AllowRecording = allowRecording,
            GroupId = GetNullableString(root, "groupId"),
            GroupName = GetNullableString(root, "groupName"),
        };
    }

    /// <summary>加入已有群（服务端校验密码）。nickname 为可选昵称，显示给群成员。</summary>
    public async Task<(string GroupId, string GroupName)> JoinGroupAsync(Guid playerUuid, string groupName, string password, string? nickname = null, CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>
        {
            ["uuid"] = playerUuid.ToString("D"),
            ["group"] = groupName,
        };
        if (!string.IsNullOrEmpty(password))
        {
            form["password"] = password;
        }

        if (!string.IsNullOrEmpty(nickname))
        {
            form["name"] = nickname;
        }

        JsonElement root = await PostAsync("/group/join", form, cancellationToken).ConfigureAwait(false);
        return (GetString(root, "groupId", string.Empty), GetString(root, "groupName", groupName));
    }

    /// <summary>创建群并加入。type: OPEN / NORMAL / ISOLATED。nickname 为可选昵称。</summary>
    public async Task<(string GroupId, string GroupName, string Type)> CreateGroupAsync(Guid playerUuid, string name, string password, string type, string? nickname = null, CancellationToken cancellationToken = default)
    {
        var form = new Dictionary<string, string>
        {
            ["uuid"] = playerUuid.ToString("D"),
            ["name"] = name,
        };
        if (!string.IsNullOrEmpty(password))
        {
            form["password"] = password;
        }

        if (!string.IsNullOrEmpty(type))
        {
            form["type"] = type;
        }

        if (!string.IsNullOrEmpty(nickname))
        {
            form["nickname"] = nickname;
        }

        JsonElement root = await PostAsync("/group/create", form, cancellationToken).ConfigureAwait(false);
        return (GetString(root, "groupId", string.Empty), GetString(root, "groupName", name), GetString(root, "type", type));
    }

    /// <summary>退出当前群。</summary>
    public async Task LeaveGroupAsync(Guid playerUuid, CancellationToken cancellationToken = default)
    {
        await PostAsync("/group/leave", new Dictionary<string, string> { ["uuid"] = playerUuid.ToString("D") }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>删除群（所有成员移出，群持久化删除，不可撤销）。</summary>
    public async Task DeleteGroupAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await PostAsync("/group/delete", new Dictionary<string, string> { ["group"] = groupName }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>主动断开：通知服务端清理连接与状态（Secret 保留）。</summary>
    public async Task DisconnectAsync(Guid playerUuid, CancellationToken cancellationToken = default)
    {
        await GetAsync($"/disconnect?uuid={playerUuid:D}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>列出服务端所有群。</summary>
    public async Task<IReadOnlyList<GroupInfo>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement root = await GetAsync("/groups", cancellationToken).ConfigureAwait(false);
        var result = new List<GroupInfo>();
        if (root.TryGetProperty("groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement group in groups.EnumerateArray())
            {
                result.Add(new GroupInfo(
                    GetString(group, "name", "?"),
                    GetBool(group, "hasPassword", false),
                    GetString(group, "type", "NORMAL"),
                    GetBool(group, "persistent", false),
                    GetBool(group, "hidden", false)));
            }
        }

        return result;
    }

    /// <summary>查询群成员（成员含在线 MC 玩家与离线独立客户端）。</summary>
    public async Task<IReadOnlyList<GroupMember>> ListMembersAsync(string groupName, CancellationToken cancellationToken = default)
    {
        JsonElement root = await PostAsync("/group/members", new Dictionary<string, string> { ["group"] = groupName }, cancellationToken).ConfigureAwait(false);
        var result = new List<GroupMember>();
        if (root.TryGetProperty("members", out JsonElement members) && members.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement member in members.EnumerateArray())
            {
                result.Add(new GroupMember(
                    GetNullableString(member, "uuid"),
                    GetNullableString(member, "name")));
            }
        }

        return result;
    }

    /// <summary>服务器状态。</summary>
    public async Task<string> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        JsonElement root = await GetAsync("/status", cancellationToken).ConfigureAwait(false);
        return root.GetRawText();
    }

    /// <summary>在线 MC 玩家列表（独立客户端不在 MC 内，不在此列）。</summary>
    public async Task<IReadOnlyList<PlayerInfo>> ListPlayersAsync(CancellationToken cancellationToken = default)
    {
        JsonElement root = await GetAsync("/players", cancellationToken).ConfigureAwait(false);
        var result = new List<PlayerInfo>();
        if (root.TryGetProperty("players", out JsonElement players) && players.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement player in players.EnumerateArray())
            {
                result.Add(new PlayerInfo(
                    GetString(player, "name", "?"),
                    GetNullableString(player, "uuid")));
            }
        }

        return result;
    }

    private async Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh-CN", 0.9));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh", 0.8));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en", 0.7));

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            root = default;
        }

        bool ok = response.IsSuccessStatusCode;
        if (ok && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out JsonElement okField) && okField.ValueKind == JsonValueKind.False)
        {
            ok = false;
        }

        if (!ok)
        {
            throw new HttpSecretException(response.StatusCode, GetError(root, body));
        }

        return root;
    }

    private async Task<JsonElement> PostAsync(string path, IReadOnlyDictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh-CN", 0.9));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh", 0.8));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("en", 0.7));

        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            root = default;
        }

        bool ok = response.IsSuccessStatusCode;
        if (ok && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out JsonElement okField) && okField.ValueKind == JsonValueKind.False)
        {
            ok = false;
        }

        if (!ok)
        {
            throw new HttpSecretException(response.StatusCode, GetError(root, body));
        }

        return root;
    }

    private static string GetError(JsonElement root, string body)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            string code = GetString(root, "code", string.Empty);
            string error = GetString(root, "error", string.Empty);
            return string.IsNullOrEmpty(error)
                ? (string.IsNullOrEmpty(code) ? body : $"({code})")
                : (string.IsNullOrEmpty(code) ? error : $"({code}) {error}");
        }

        return body;
    }

    private static void ParseAddress(string address, ref string host, ref int port)
    {
        int colon = address.LastIndexOf(':');
        if (colon > 0 && colon < address.Length - 1 && int.TryParse(address[(colon + 1)..], out int parsedPort))
        {
            host = address[..colon];
            port = parsedPort;
        }
        else
        {
            host = address;
        }
    }

    private static Guid ParseUuid(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element) || !Guid.TryParse(element.GetString(), out Guid value))
        {
            throw new HttpSecretException(HttpStatusCode.OK, $"响应缺少有效的 {name} 字段");
        }

        return value;
    }

    private static int GetInt(JsonElement root, string name, int fallback)
    {
        return root.TryGetProperty(name, out JsonElement element) && element.TryGetInt32(out int value) ? value : fallback;
    }

    private static bool GetBool(JsonElement root, string name, bool fallback)
    {
        return root.TryGetProperty(name, out JsonElement element) ? element.GetBoolean() : fallback;
    }

    private static string GetString(JsonElement root, string name, string fallback)
    {
        return root.TryGetProperty(name, out JsonElement element) ? element.GetString() ?? fallback : fallback;
    }

    private static string? GetNullableString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
    }
}

public sealed record GroupInfo(string Name, bool HasPassword, string Type, bool Persistent, bool Hidden)
{
    public override string ToString()
    {
        return Name + (HasPassword ? " 🔒" : string.Empty) + (Type != "NORMAL" ? $" [{Type}]" : string.Empty);
    }
}

public sealed record GroupMember(string? Uuid, string? Name)
{
    public override string ToString()
    {
        string id = Uuid is { Length: >= 8 } ? Uuid[..8] : "?";
        return string.IsNullOrEmpty(Name) ? id : $"{Name} ({id})";
    }
}

/// <summary>在线 MC 玩家（/players 响应项）。</summary>
public sealed record PlayerInfo(string Name, string? Uuid)
{
    public override string ToString()
    {
        string id = Uuid is { Length: >= 8 } ? Uuid[..8] : "?";
        return $"{Name} ({id})";
    }
}

public sealed class HttpSecretException : Exception
{
    public HttpSecretException(HttpStatusCode statusCode, string message)
        : base($"HTTP {statusCode:D} ({(int)statusCode}): {message}")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
