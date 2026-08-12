using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SkyVoice.Core.Bridge;

/// <summary>
///     极简 HTTP 服务（0.0.0.0:28890），提供网页版客户端页面与同源 /api 反向代理。
///     路由：
///       GET  /          → 网页客户端（v2）
///       GET  /api.html  → API 演示台
///       GET/POST /api   → 同源代理到语音服务器 HTTP 接口（服务端无需开放 CORS）
///       其他            → 404
/// </summary>
public sealed class HttpPageServer : IDisposable
{
    private const int MaxRequestHeaderBytes = 16 * 1024;
    private const int MaxProxyBodyBytes = 64 * 1024; // [fix] 上限 64KB，防大 body 撑爆内存
    private const int MaxProxyResponseBytes = 1 * 1024 * 1024; // [P13] 代理响应体上限 1MB

    private readonly byte[] _pageBytes;
    private readonly byte[] _demoBytes;
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };
    private TcpListener? _listener;
    private bool _running;

    public HttpPageServer()
    {
        _pageBytes = LoadEmbeddedResource("SkyVoice.Resources.web.index.html");
        _demoBytes = LoadEmbeddedResource("SkyVoice.Resources.web.api-demo.html");
    }

    public event Action<string>? Log;

    public void Start(int port)
    {
        Stop();
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _running = true;
        _ = Task.Run(AcceptLoop);
        Log?.Invoke($"网页客户端: http://localhost:{port}/  (API 演示台: /api.html)");
    }

    public void Stop()
    {
        _running = false;
        _listener?.Stop();
        _listener = null;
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
            using (client)
            {
                NetworkStream stream = client.GetStream();
                // [P4] 请求超时：慢客户端/半开连接 15 秒内未完成请求即断开，防线程占用
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                CancellationToken ct = timeout.Token;

                // 读取请求头直到 \r\n\r\n（上限 16KB）
                var headerBytes = new byte[MaxRequestHeaderBytes];
                int headerLen = 0;
                int headerEnd = -1;
                while (headerLen < MaxRequestHeaderBytes)
                {
                    int read = await stream.ReadAsync(headerBytes, headerLen, MaxRequestHeaderBytes - headerLen, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    headerLen += read;
                    for (int i = Math.Max(0, headerLen - read - 3); i < headerLen - 3; i++)
                    {
                        if (headerBytes[i] == '\r' && headerBytes[i + 1] == '\n' && headerBytes[i + 2] == '\r' && headerBytes[i + 3] == '\n')
                        {
                            headerEnd = i + 4;
                            break;
                        }
                    }

                    if (headerEnd >= 0)
                    {
                        break;
                    }
                }

                if (headerEnd < 0)
                {
                    return; // 请求头不完整/超限
                }

                string[] lines = Encoding.ASCII.GetString(headerBytes, 0, headerEnd).Split("\r\n");
                if (lines.Length == 0)
                {
                    return;
                }

                string[] parts = lines[0].Split(' ');
                if (parts.Length < 2)
                {
                    return;
                }

                string method = parts[0].ToUpperInvariant();
                string target = parts[1];

                // 解析 Content-Length（POST 转发 body 用）
                int contentLength = 0;
                foreach (string line in lines)
                {
                    const string prefix = "Content-Length:";
                    if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(line.AsSpan(prefix.Length).Trim(), out int cl))
                    {
                        contentLength = cl;
                        break;
                    }
                }

                // 读取 body（上限 64KB）；头部读取时可能已带出 body 起始字节
                byte[] body = Array.Empty<byte>();
                if (contentLength > 0)
                {
                    int toRead = Math.Min(contentLength, MaxProxyBodyBytes);
                    body = new byte[toRead];
                    int offset = 0;
                    if (headerLen > headerEnd)
                    {
                        int n = Math.Min(headerLen - headerEnd, toRead);
                        Array.Copy(headerBytes, headerEnd, body, 0, n);
                        offset = n;
                    }

                    while (offset < toRead)
                    {
                        int read = await stream.ReadAsync(body, offset, toRead - offset, ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        offset += read;
                    }

                    if (offset < body.Length)
                    {
                        Array.Resize(ref body, offset);
                    }
                }

                // 路由：path?query
                string path = target;
                string? query = null;
                int qIndex = target.IndexOf('?');
                if (qIndex >= 0)
                {
                    path = target[..qIndex];
                    query = target[(qIndex + 1)..];
                }

                if (method == "GET" && path == "/")
                {
                    await SendResponseAsync(stream, 200, "text/html; charset=utf-8", _pageBytes).ConfigureAwait(false);
                }
                else if (method == "GET" && path == "/api.html")
                {
                    await SendResponseAsync(stream, 200, "text/html; charset=utf-8", _demoBytes).ConfigureAwait(false);
                }
                else if (path == "/api" && (method is "GET" or "POST"))
                {
                    await HandleApiProxyAsync(stream, method, query, body).ConfigureAwait(false);
                }
                else
                {
                    await SendTextAsync(stream, 404, "text/plain; charset=utf-8", "404 Not Found").ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            // 单个请求失败忽略
        }
    }

    /// <summary>
    ///     /api 同源反向代理：query 参数 server/port/token/path + 透传参数。
    ///     （与 Java 版 BridgeMain 一致；仅本机/可信网络可用时使用）
    /// </summary>
    private async Task HandleApiProxyAsync(NetworkStream stream, string method, string? query, byte[] body)
    {
        Dictionary<string, string> q = ParseQuery(query);
        string? server = Get(q, "server");
        string? token = Get(q, "token");
        string? path = Get(q, "path");
        int targetPort = ParseInt(Get(q, "port"), 28888);

        // [sec] path 必须以 / 开头且不含 '..'，防止拼接出任意 URL
        if (server is null || token is null || path is null || !path.StartsWith('/') || path.Contains(".."))
        {
            await SendTextAsync(stream, 400, "application/json", "{\"ok\":false,\"error\":\"missing or invalid server/token/path\"}").ConfigureAwait(false);
            return;
        }

        // 拼接透传参数（除 server/port/token/path 外的 query）
        var qs = new StringBuilder();
        foreach ((string key, string value) in q)
        {
            if (key is "server" or "port" or "token" or "path")
            {
                continue;
            }

            if (qs.Length > 0)
            {
                qs.Append('&');
            }

            qs.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        string url = $"http://{server}:{targetPort}{path}" + (qs.Length > 0 ? "?" + qs : string.Empty);

        try
        {
            using var request = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh-CN", 0.9));
            if (method == "POST")
            {
                // 透传 form body
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            }

            using HttpResponseMessage response = await _http.SendAsync(request).ConfigureAwait(false);
            // [P13] 流式读取代理响应并限制大小，防对端超大响应撑爆内存
            using Stream responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var responseBuffer = new MemoryStream();
            var chunk = new byte[8192];
            long total = 0;
            while (true)
            {
                int read = await responseStream.ReadAsync(chunk).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                if (total > MaxProxyResponseBytes)
                {
                    await SendTextAsync(stream, 502, "application/json", "{\"ok\":false,\"error\":\"响应过大\"}").ConfigureAwait(false);
                    return;
                }

                responseBuffer.Write(chunk, 0, read);
            }

            await SendResponseAsync(stream, (int)response.StatusCode, "application/json", responseBuffer.ToArray()).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            await SendTextAsync(stream, 502, "application/json", "{\"ok\":false,\"error\":\"连接服务器超时\"}").ConfigureAwait(false);
        }
        catch (Exception)
        {
            // [sec] 不回显异常细节（避免泄露内网路径/堆栈）
            await SendTextAsync(stream, 502, "application/json", "{\"ok\":false,\"error\":\"转发失败\"}").ConfigureAwait(false);
        }
    }

    private static async Task SendResponseAsync(NetworkStream stream, int status, string contentType, byte[] payload)
    {
        string reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            404 => "Not Found",
            _ => "Bad Gateway",
        };
        string header =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
        await stream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task SendTextAsync(NetworkStream stream, int status, string contentType, string text)
    {
        await SendResponseAsync(stream, status, contentType, Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
    }

    /// <summary>解析 query（URL 解码，' + ' 视为空格，与 URLSearchParams 编码互逆）。</summary>
    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var map = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(query))
        {
            return map;
        }

        foreach (string pair in query.Split('&'))
        {
            string[] kv = pair.Split('=', 2);
            if (kv.Length != 2)
            {
                continue;
            }

            try
            {
                map[Uri.UnescapeDataString(kv[0].Replace('+', ' '))] = Uri.UnescapeDataString(kv[1].Replace('+', ' '));
            }
            catch (Exception)
            {
                // 单个参数解析失败忽略
            }
        }

        return map;
    }

    private static string? Get(Dictionary<string, string> map, string key)
    {
        return map.TryGetValue(key, out string? value) ? value : null;
    }

    private static int ParseInt(string? value, int fallback)
    {
        return int.TryParse(value, out int result) ? result : fallback;
    }

    private static byte[] LoadEmbeddedResource(string name)
    {
        try
        {
            Assembly assembly = typeof(HttpPageServer).Assembly;
            using Stream? stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
            {
                return Array.Empty<byte>();
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
