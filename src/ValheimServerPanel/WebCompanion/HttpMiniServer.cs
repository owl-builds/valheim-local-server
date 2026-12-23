using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ValheimServerPanel.WebCompanion;

public sealed class HttpMiniServer : IDisposable
{
    private const int MaxHeaderBytes = 8 * 1024;
    private const int MaxBodyBytes = 16 * 1024;
    private const int MaxConcurrentClients = 32;
    private const string CspHeader =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Dictionary<string, (string FileName, string ContentType)> StaticFiles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["/"] = ("index.html", "text/html; charset=utf-8"),
            ["/index.html"] = ("index.html", "text/html; charset=utf-8"),
            ["/styles.css"] = ("styles.css", "text/css; charset=utf-8"),
            ["/app.js"] = ("app.js", "application/javascript; charset=utf-8")
        };

    private readonly WebCompanionOptions _options;
    private readonly AdminAuthService _auth;
    private readonly CompanionStateCoordinator _coordinator;
    private readonly SemaphoreSlim _clientSemaphore = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly List<TcpListener> _listeners = new();
    private readonly List<Task> _acceptTasks = new();
    private readonly Dictionary<string, (byte[] Bytes, string ETag, string ContentType)> _staticCache =
        new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;

    public List<string> BoundEndpoints { get; } = new();
    public int LoadedStaticAssetsCount => _staticCache.Count;

    public HttpMiniServer(
        WebCompanionOptions options,
        AdminAuthService auth,
        CompanionStateCoordinator coordinator)
    {
        _options = options;
        _auth = auth;
        _coordinator = coordinator;
        LoadStaticAssets();
    }

    public void Start(IEnumerable<IPAddress> bindAddresses)
    {
        _cts = new CancellationTokenSource();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var addr in bindAddresses)
        {
            var key = $"{addr}:{_options.Port}";
            if (!seen.Add(key))
            {
                continue;
            }

            var listener = new TcpListener(addr, _options.Port);
            listener.Start(64);
            _listeners.Add(listener);
            BoundEndpoints.Add($"http://{addr}:{_options.Port}");

            var captured = listener;
            _acceptTasks.Add(Task.Run(() => AcceptLoopAsync(captured, _cts.Token)));
        }

        if (_listeners.Count == 0)
        {
            throw new InvalidOperationException("Не удалось привязать ни один HTTP-сокет.");
        }
    }

    public async Task StopAsync()
    {
        if (_cts != null)
        {
            _cts.Cancel();
        }

        foreach (var listener in _listeners)
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Игнорируем закрытие сокета
            }
        }

        if (_acceptTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(_acceptTasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Игнорируем отмену цикла принятия соединений
            }
        }
    }

    private void LoadStaticAssets()
    {
        foreach (var pair in StaticFiles)
        {
            var fullPath = Path.Combine(_options.WebRoot, pair.Value.FileName);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            var bytes = File.ReadAllBytes(fullPath);
            var etag = "\"" + Convert.ToHexString(SHA256.HashData(bytes)).Substring(0, 16) + "\"";
            _staticCache[pair.Key] = (bytes, etag, pair.Value.ContentType);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (!_clientSemaphore.Wait(0))
            {
                try
                {
                    client.Close();
                }
                catch
                {
                    // Игнорируем ошибку закрытия лишнего клиента
                }
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client, ct).ConfigureAwait(false);
                }
                finally
                {
                    _clientSemaphore.Release();
                }
            });
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.Loopback;

            using var stream = client.GetStream();
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(TimeSpan.FromSeconds(5));

            try
            {
                var req = await ReadRequestAsync(stream, ioCts.Token).ConfigureAwait(false);
                if (req == null)
                {
                    return;
                }

                if (req.TooLarge)
                {
                    await WriteJsonAsync(stream, 413, "Payload Too Large", new ErrorResponse
                    {
                        Ok = false,
                        Error = "payload_too_large",
                        Message = "Тело запроса превышает допустимый лимит 16 КБ."
                    }, null, ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (req.BadRequest)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new ErrorResponse
                    {
                        Ok = false,
                        Error = "bad_request",
                        Message = "Некорректный HTTP-запрос."
                    }, null, ioCts.Token).ConfigureAwait(false);
                    return;
                }

                await RouteAsync(req, remoteIp, stream, ioCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Не роняем сервер из-за обрыва соединения клиентом или таймаута
            }
        }
    }

    private async Task RouteAsync(ParsedHttpRequest req, IPAddress remoteIp, NetworkStream stream, CancellationToken ct)
    {
        var method = req.Method;
        var path = req.Path;

        // 1. Статические файлы строго по белому списку
        if (method == "GET" && path == "/favicon.ico")
        {
            await WriteResponseAsync(stream, 204, "No Content", "image/x-icon", Array.Empty<byte>(), isApi: false, null, null, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && _staticCache.TryGetValue(path, out var asset))
        {
            if (req.Headers.TryGetValue("if-none-match", out var inm) &&
                string.Equals(inm.Trim(), asset.ETag, StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 304, "Not Modified", asset.ContentType, Array.Empty<byte>(), isApi: false, asset.ETag, null, ct).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 200, "OK", asset.ContentType, asset.Bytes, isApi: false, asset.ETag, null, ct).ConfigureAwait(false);
            return;
        }

        // 2. Публичный health-check
        if (method == "GET" && path == "/api/health")
        {
            var snap = _coordinator.GetStatusSnapshot();
            await WriteJsonAsync(stream, 200, "OK", new HealthResponse
            {
                Ok = true,
                Mode = snap.Mode,
                Version = "2.1.0",
                UpdatedUtc = snap.UpdatedUtc
            }, null, ct).ConfigureAwait(false);
            return;
        }

        // 3. Публичные read-only маршруты
        if (method == "GET" && path == "/api/public/status")
        {
            await WriteJsonAsync(stream, 200, "OK", _coordinator.GetStatusSnapshot(), null, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/api/public/mods")
        {
            await WriteJsonAsync(stream, 200, "OK", _coordinator.GetModsSnapshot(), null, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/api/public/backups")
        {
            await WriteJsonAsync(stream, 200, "OK", _coordinator.GetBackupsSnapshot(), null, ct).ConfigureAwait(false);
            return;
        }

        // 4. Авторизация админа
        if (method == "POST" && path == "/api/admin/login")
        {
            AdminLoginRequest? body;
            try
            {
                body = JsonSerializer.Deserialize<AdminLoginRequest>(req.Body, JsonOpts);
            }
            catch
            {
                await WriteJsonAsync(stream, 400, "Bad Request", new ErrorResponse
                {
                    Ok = false,
                    Error = "invalid_json",
                    Message = "Некорректный JSON."
                }, null, ct).ConfigureAwait(false);
                return;
            }

            var pinValue = body?.Pin ?? body?.Password;
            var res = _auth.Login(pinValue, remoteIp);

            switch (res.Kind)
            {
                case AuthLoginResultKind.Success:
                    await WriteJsonAsync(stream, 200, "OK", new AdminLoginResponse
                    {
                        Ok = true,
                        Token = res.Token,
                        ExpiresAtUtc = res.ExpiresAtUtc?.ToString("O"),
                        IdleTimeoutSec = res.IdleTimeoutSec
                    }, null, ct).ConfigureAwait(false);
                    return;

                case AuthLoginResultKind.PinRequired:
                    await WriteJsonAsync(stream, 401, "Unauthorized", new ErrorResponse
                    {
                        Ok = false,
                        Error = "pin_required",
                        Message = "Введите PIN-код администратора."
                    }, new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer realm=\"ValheimServerTools\"" }, ct).ConfigureAwait(false);
                    return;

                case AuthLoginResultKind.InvalidPin:
                    await WriteJsonAsync(stream, 403, "Forbidden", new ErrorResponse
                    {
                        Ok = false,
                        Error = "invalid_pin",
                        Message = res.AttemptsRemaining > 0
                            ? $"Неверный PIN. Осталось попыток: {res.AttemptsRemaining}."
                            : "Неверный PIN. Достигнут лимит попыток, вход временно заблокирован.",
                        RateLimited = false,
                        AttemptsRemaining = res.AttemptsRemaining
                    }, null, ct).ConfigureAwait(false);
                    return;

                case AuthLoginResultKind.RateLimited:
                    await WriteJsonAsync(stream, 429, "Too Many Requests", new ErrorResponse
                    {
                        Ok = false,
                        Error = "rate_limited",
                        Message = $"Слишком много попыток. Повтор через {res.RetryAfterSec} с.",
                        RateLimited = true,
                        RetryAfterSec = res.RetryAfterSec
                    }, new Dictionary<string, string> { ["Retry-After"] = res.RetryAfterSec.ToString() }, ct).ConfigureAwait(false);
                    return;
            }
        }

        // 5. Защищённые админские маршруты (строго Bearer / X-Admin-Token)
        if (path.StartsWith("/api/admin/", StringComparison.Ordinal))
        {
            var token = ExtractAdminToken(req.Headers);
            if (!_auth.ValidateToken(token, out _))
            {
                await WriteJsonAsync(stream, 401, "Unauthorized", new ErrorResponse
                {
                    Ok = false,
                    Error = "unauthorized",
                    Message = "Требуется авторизация администратора."
                }, new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer realm=\"ValheimServerTools\"" }, ct).ConfigureAwait(false);
                return;
            }

            var ipKey = AdminAuthService.NormalizeIpKey(remoteIp);

            if (method == "POST" && path == "/api/admin/logout")
            {
                _auth.Logout(token, remoteIp);
                await WriteJsonAsync(stream, 200, "OK", new { ok = true }, null, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/admin/logs")
            {
                var source = req.Query.TryGetValue("source", out var s) ? s.Trim().ToLowerInvariant() : "server";
                if (source != "server" && source != "bepinex")
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new ErrorResponse
                    {
                        Ok = false,
                        Error = "invalid_source",
                        Message = "Допустимые источники логов: server, bepinex."
                    }, null, ct).ConfigureAwait(false);
                    return;
                }

                int lines = 120;
                if (req.Query.TryGetValue("lines", out var rawLines) && int.TryParse(rawLines, out var parsedLines))
                {
                    lines = Math.Clamp(parsedLines, 10, 500);
                }

                var logs = _coordinator.GetLogs(source, lines);
                await WriteJsonAsync(stream, 200, "OK", logs, null, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/admin/action")
            {
                AdminActionRequest? body;
                try
                {
                    body = JsonSerializer.Deserialize<AdminActionRequest>(req.Body, JsonOpts);
                }
                catch
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new ErrorResponse
                    {
                        Ok = false,
                        Error = "invalid_json",
                        Message = "Некорректный JSON."
                    }, null, ct).ConfigureAwait(false);
                    return;
                }

                if (body == null)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", new ErrorResponse
                    {
                        Ok = false,
                        Error = "invalid_request",
                        Message = "Пустое тело запроса."
                    }, null, ct).ConfigureAwait(false);
                    return;
                }

                var (statusCode, actionResp) = await _coordinator.ExecuteAdminActionAsync(body, ct).ConfigureAwait(false);
                _auth.RecordAudit(ipKey, $"action:{body.Action}", actionResp.Ok, actionResp.Error ?? "ok");
                await WriteJsonAsync(stream, statusCode, ReasonPhrase(statusCode), actionResp, null, ct).ConfigureAwait(false);
                return;
            }
        }

        await WriteJsonAsync(stream, 404, "Not Found", new ErrorResponse
        {
            Ok = false,
            Error = "not_found",
            Message = "Ресурс не найден."
        }, null, ct).ConfigureAwait(false);
    }

    private static string? ExtractAdminToken(Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("authorization", out var authVal) && !string.IsNullOrWhiteSpace(authVal))
        {
            const string prefix = "Bearer ";
            if (authVal.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return authVal.Substring(prefix.Length).Trim();
            }
        }

        if (headers.TryGetValue("x-admin-token", out var xToken) && !string.IsNullOrWhiteSpace(xToken))
        {
            return xToken.Trim();
        }

        return null;
    }

    private static async Task<ParsedHttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var headerStream = new MemoryStream();
        int headerEnd = -1;

        while (headerStream.Length < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            headerStream.Write(buffer, 0, read);
            headerEnd = FindHeaderTerminator(headerStream.GetBuffer(), (int)headerStream.Length);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return new ParsedHttpRequest { BadRequest = true };
        }

        var allBytes = headerStream.ToArray();
        var headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return new ParsedHttpRequest { BadRequest = true };
        }

        var reqLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 2)
        {
            return new ParsedHttpRequest { BadRequest = true };
        }

        var method = reqLine[0].ToUpperInvariant();
        var rawTarget = reqLine[1];
        var (path, query) = ParseTarget(rawTarget);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var key = lines[i].Substring(0, colon).Trim();
            var value = lines[i].Substring(colon + 1).Trim();
            if (!headers.ContainsKey(key))
            {
                headers[key] = value;
            }
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out var clStr))
        {
            if (!int.TryParse(clStr, out contentLength) || contentLength < 0)
            {
                return new ParsedHttpRequest { BadRequest = true };
            }

            if (contentLength > MaxBodyBytes)
            {
                return new ParsedHttpRequest { TooLarge = true };
            }
        }

        int bodyStart = headerEnd + 4;
        var bodyBytes = new byte[contentLength];
        int alreadyRead = Math.Min(contentLength, Math.Max(0, allBytes.Length - bodyStart));
        if (alreadyRead > 0)
        {
            Buffer.BlockCopy(allBytes, bodyStart, bodyBytes, 0, alreadyRead);
        }

        int remaining = contentLength - alreadyRead;
        int pos = alreadyRead;
        while (remaining > 0)
        {
            int n = await stream.ReadAsync(bodyBytes.AsMemory(pos, remaining), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            pos += n;
            remaining -= n;
        }

        return new ParsedHttpRequest
        {
            Method = method,
            Path = path,
            Query = query,
            Headers = headers,
            Body = contentLength > 0 ? Encoding.UTF8.GetString(bodyBytes, 0, pos) : string.Empty
        };
    }

    private static int FindHeaderTerminator(byte[] data, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static (string Path, Dictionary<string, string> Query) ParseTarget(string rawTarget)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = rawTarget.IndexOf('?');
        string rawPath = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;
        string rawQuery = qIdx >= 0 ? rawTarget.Substring(qIdx + 1) : string.Empty;

        if (!string.IsNullOrEmpty(rawQuery))
        {
            foreach (var part in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    var k = Uri.UnescapeDataString(part.Substring(0, eq).Replace('+', ' '));
                    var v = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                    query[k] = v;
                }
            }
        }

        return (rawPath, query);
    }

    private static Task WriteJsonAsync<T>(
        NetworkStream stream,
        int statusCode,
        string reason,
        T payload,
        Dictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        return WriteResponseAsync(stream, statusCode, reason, "application/json; charset=utf-8", bytes, isApi: true, null, extraHeaders, ct);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        bool isApi,
        string? etag,
        Dictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        var sb = new StringBuilder(512);
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Permissions-Policy: geolocation=(), microphone=(), camera=(), payment=(), usb=()\r\n");
        sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
        sb.Append($"Content-Security-Policy: {CspHeader}\r\n");

        if (isApi)
        {
            sb.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
            sb.Append("Pragma: no-cache\r\n");
        }
        else
        {
            sb.Append("Cache-Control: no-cache\r\n");
        }

        if (!string.IsNullOrEmpty(etag))
        {
            sb.Append($"ETag: {etag}\r\n");
        }

        if (extraHeaders != null)
        {
            foreach (var kv in extraHeaders)
            {
                sb.Append($"{kv.Key}: {kv.Value}\r\n");
            }
        }

        sb.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int code) => code switch
    {
        200 => "OK",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        _ => "OK"
    };

    public void Dispose()
    {
        _cts?.Dispose();
        _clientSemaphore.Dispose();
    }

    private sealed class ParsedHttpRequest
    {
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public Dictionary<string, string> Query { get; init; } = new();
        public Dictionary<string, string> Headers { get; init; } = new();
        public string Body { get; init; } = string.Empty;
        public bool BadRequest { get; init; }
        public bool TooLarge { get; init; }
    }
}
