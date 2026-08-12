using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SkyVoice.Core.Net;

namespace SkyVoice.Core.Bridge;

/// <summary>
///     WebSocket 语音桥服务端（0.0.0.0:28889）：
///     浏览器连这里，每个连接对应一个 UDP 语音会话。
///     消息协议与 Java 版 v2 一致：
///       text JSON: {type:"hello", server, httpPort, token, uuid, group, password, nickname}
///                  {type:"listGroups"|"joinGroup"|"leaveGroup"|"createGroup"|"deleteGroup"|"members"|"disconnect"|"ping"}
///       binary: 上行 20ms PCM 帧（960 samples, 16bit little-endian, 1920 字节）
///               下行 24k 帧（480 samples, 960 字节，桥内降采样）
/// </summary>
public sealed class WebBridgeServer : IDisposable
{
    private readonly ConcurrentDictionary<WebSocketConnection, BridgeSession> _sessions = new();
    /// <summary>每个连接的服务器/身份参数（用于群管理操作）。</summary>
    private readonly ConcurrentDictionary<WebSocketConnection, HelloInfo> _hellos = new();
    private TcpListener? _listener;
    private bool _running;

    public event Action<string>? Log;

    public int ConnectedSessions => _sessions.Count;

    public void Start(int port)
    {
        Stop();
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _running = true;
        _ = Task.Run(AcceptLoop);
        Log?.Invoke($"WebSocket 语音桥已启动: ws://0.0.0.0:{port}");
    }

    public void Stop()
    {
        _running = false;
        _listener?.Stop();
        _listener = null;
        foreach ((WebSocketConnection connection, BridgeSession session) in _sessions)
        {
            session.Dispose();
            connection.Dispose();
        }

        _sessions.Clear();
        _hellos.Clear();
    }

    private async Task AcceptLoop()
    {
        while (_running && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => HandleClient(client));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        try
        {
            // [P11] 握手超时：只连不发的客户端 10 秒内未完成握手即断开（防线程池线程占用）
            using var handshakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            WebSocketConnection? connection = await WebSocketConnection.AcceptAsync(client, handshakeTimeout.Token).ConfigureAwait(false);
            if (connection is null)
            {
                client.Dispose();
                return;
            }

            connection.TextReceived += message => HandleText(connection, message);
            connection.BinaryReceived += data => HandleBinary(connection, data);
            connection.Closed += () => CloseSession(connection, "WS closed");
            connection.Start();
            Log?.Invoke("WS 连接: " + client.Client.RemoteEndPoint);
        }
        catch (Exception)
        {
            client.Dispose();
        }
    }

    private void HandleText(WebSocketConnection connection, string message)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(message);
            JsonElement root = doc.RootElement;
            string type = GetMessageType(root);

            switch (type)
            {
                case "hello":
                    HandleHello(connection, root);
                    break;
                case "disconnect":
                    CloseSession(connection, "user disconnect");
                    connection.SendText("{\"type\":\"status\",\"msg\":\"idle\"}");
                    break;
                case "ping":
                    connection.SendText("{\"type\":\"pong\"}");
                    break;
                case "listGroups":
                    HandleListGroups(connection);
                    break;
                case "joinGroup":
                    HandleJoinGroup(connection, root);
                    break;
                case "leaveGroup":
                    HandleLeaveGroup(connection);
                    break;
                case "createGroup":
                    HandleCreateGroup(connection, root);
                    break;
                case "deleteGroup":
                    HandleDeleteGroup(connection, root);
                    break;
                case "members":
                    HandleMembers(connection);
                    break;
                default:
                    SendError(connection, "未知消息类型: " + type);
                    break;
            }
        }
        catch (Exception ex)
        {
            connection.SendText("{\"type\":\"error\",\"msg\":\"无效消息: " + ex.Message.Replace("\"", "'") + "\"}");
        }
    }

    private void HandleBinary(WebSocketConnection connection, byte[] data)
    {
        if (_sessions.TryGetValue(connection, out BridgeSession? session))
        {
            session.SendPcm(data);
        }
    }

    private void HandleHello(WebSocketConnection connection, JsonElement root)
    {
        if (_sessions.TryGetValue(connection, out BridgeSession? old))
        {
            old.Close("replaced");
            _sessions.TryRemove(connection, out _);
        }

        string server = GetString(root, "server", string.Empty);
        int httpPort = GetInt(root, "httpPort", 28888);
        string token = GetString(root, "token", string.Empty);
        string uuidStr = GetString(root, "uuid", string.Empty);
        string group = GetString(root, "group", string.Empty);

        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(token) || !Guid.TryParse(uuidStr, out Guid uuid))
        {
            SendError(connection, "缺少 server/token/uuid 或 UUID 格式不对");
            return;
        }

        _hellos[connection] = new HelloInfo(server, httpPort, token, uuid, group);

        var session = new BridgeSession(connection, server, httpPort, token);
        _sessions[connection] = session;
        _ = session.StartAsync(root);
    }

    // ---- 群管理（转发到语音服务器的 HTTP 接口）----

    private void HandleListGroups(WebSocketConnection connection)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var groups = await new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token).ListGroupsAsync().ConfigureAwait(false);
                var list = new JsonArray();
                foreach (GroupInfo g in groups)
                {
                    list.Add(new JsonObject
                    {
                        ["name"] = g.Name,
                        ["hasPassword"] = g.HasPassword,
                        ["type"] = g.Type,
                    });
                }

                connection.SendText(new JsonObject { ["type"] = "groups", ["list"] = list }.ToJsonString());
            }
            catch (Exception ex)
            {
                SendError(connection, "获取群列表失败: " + ex.Message);
            }
        });
    }

    /// <summary>网页点击群列表「加入」：换群（服务端按状态路由，无需重建 UDP）。</summary>
    private void HandleJoinGroup(WebSocketConnection connection, JsonElement root)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        string name = GetString(root, "group", string.Empty);
        string password = GetString(root, "password", string.Empty);
        if (string.IsNullOrEmpty(name))
        {
            SendError(connection, "群名不能为空");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var http = new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token);
                string groupId = (await http.JoinGroupAsync(hi.Uuid, name, password).ConfigureAwait(false)).GroupId;
                hi.Group = name; // 更新当前群（成员查询用）
                connection.SendText(new JsonObject { ["type"] = "joined", ["msg"] = $"已加入群: {name} (groupId={groupId})" }.ToJsonString());
            }
            catch (Exception ex)
            {
                SendError(connection, "加入群失败: " + ex.Message);
            }
        });
    }

    /// <summary>网页点击「离开群」：退出当前群（群归属清空，UDP 连接保留）。</summary>
    private void HandleLeaveGroup(WebSocketConnection connection)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token).LeaveGroupAsync(hi.Uuid).ConfigureAwait(false);
                hi.Group = null;
                connection.SendText("{\"type\":\"left\",\"msg\":\"已退出群\"}");
            }
            catch (Exception ex)
            {
                SendError(connection, "退出群失败: " + ex.Message);
            }
        });
    }

    private void HandleCreateGroup(WebSocketConnection connection, JsonElement root)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        string name = GetString(root, "name", string.Empty);
        string password = GetString(root, "password", string.Empty);
        // [fix] 群类型键：网页用 groupType 避免与消息类型同名；兼容旧客户端传 type（此时取最后一个 type 键）
        string type = GetString(root, "groupType", GetString(root, "type", string.Empty));
        if (string.IsNullOrEmpty(name))
        {
            SendError(connection, "群名不能为空");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var http = new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token);
                string groupId = (await http.CreateGroupAsync(hi.Uuid, name, password, type).ConfigureAwait(false)).GroupId;
                connection.SendText(new JsonObject { ["type"] = "groupCreated", ["msg"] = $"群创建成功: {name} (groupId={groupId})" }.ToJsonString());
            }
            catch (Exception ex)
            {
                SendError(connection, "创建群失败: " + ex.Message);
            }
        });
    }

    private void HandleDeleteGroup(WebSocketConnection connection, JsonElement root)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        string name = GetString(root, "name", string.Empty);
        if (string.IsNullOrEmpty(name))
        {
            SendError(connection, "群名不能为空");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token).DeleteGroupAsync(name).ConfigureAwait(false);
                connection.SendText(new JsonObject { ["type"] = "groupDeleted", ["msg"] = $"群已删除: {name}" }.ToJsonString());
            }
            catch (Exception ex)
            {
                SendError(connection, "删除群失败: " + ex.Message);
            }
        });
    }

    private void HandleMembers(WebSocketConnection connection)
    {
        if (GetHello(connection) is not { } hi)
        {
            return;
        }

        if (string.IsNullOrEmpty(hi.Group))
        {
            connection.SendText("{\"type\":\"members\",\"list\":[]}");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var members = await new HttpSecretClient(hi.Server, hi.HttpPort, hi.Token).ListMembersAsync(hi.Group).ConfigureAwait(false);
                var list = new JsonArray();
                foreach (GroupMember m in members)
                {
                    string id = m.Uuid ?? string.Empty;
                    list.Add(new JsonObject
                    {
                        ["uuid"] = id,
                        // 无昵称时用 UUID 前 8 位兜底（与 Java 版一致）
                        ["name"] = string.IsNullOrEmpty(m.Name) ? (id.Length >= 8 ? id[..8] : "?") : m.Name,
                    });
                }

                connection.SendText(new JsonObject { ["type"] = "members", ["list"] = list }.ToJsonString());
            }
            catch (Exception ex)
            {
                SendError(connection, "获取群成员失败: " + ex.Message);
            }
        });
    }

    private HelloInfo? GetHello(WebSocketConnection connection)
    {
        if (_hellos.TryGetValue(connection, out HelloInfo? hi))
        {
            return hi;
        }

        SendError(connection, "请先连接");
        return null;
    }

    private static void SendError(WebSocketConnection connection, string message)
    {
        connection.SendText("{\"type\":\"error\",\"msg\":\"" + EscapeJson(message) + "\"}");
    }

    /// <summary>
    ///     [fix] 取消息类型：取第一个 "type" 键（System.Text.Json 对重复键返回最后一个，
    ///     而 createGroup 消息里群类型键也可能叫 type，不能依赖 TryGetProperty）。
    /// </summary>
    private static string GetMessageType(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Name == "type" && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    private static string EscapeJson(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }

    private static string GetString(JsonElement element, string name, string fallback)
    {
        return element.TryGetProperty(name, out JsonElement value) ? value.GetString() ?? fallback : fallback;
    }

    private static int GetInt(JsonElement element, string name, int fallback)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int result) ? result : fallback;
    }

    private void CloseSession(WebSocketConnection connection, string reason)
    {
        _hellos.TryRemove(connection, out _);
        if (_sessions.TryRemove(connection, out BridgeSession? session))
        {
            session.Close(reason);
            session.Dispose();
        }

        // [P6] 释放连接 socket（正常关闭路径此前从不 Dispose，每关一个页面泄漏一个连接）
        connection.Dispose();
    }

    /// <summary>每个连接的服务器/身份参数（用于群管理操作）。</summary>
    private sealed class HelloInfo
    {
        public HelloInfo(string server, int httpPort, string token, Guid uuid, string? group)
        {
            Server = server;
            HttpPort = httpPort;
            Token = token;
            Uuid = uuid;
            Group = group;
        }

        public string Server { get; }

        public int HttpPort { get; }

        public string Token { get; }

        public Guid Uuid { get; }

        public string? Group { get; set; }
    }

    public void Dispose()
    {
        Stop();
    }
}
