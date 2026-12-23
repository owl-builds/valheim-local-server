using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ValheimServerPanel.WebCompanion;

public sealed class BridgeStatusResult
{
    public bool Connected { get; init; }
    public bool HardOffline { get; init; }
    public BridgeStatusPayload? Status { get; init; }
    public double RamUsedMb { get; init; }
    public double CpuPercent { get; init; }
}

public sealed class BridgeProxyClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _projectRoot;
    private readonly DiskDataReader _diskReader;
    private readonly HttpClient _http;
    private readonly object _endpointLock = new();

    private BridgeEndpointInfo? _cachedEndpoint;
    private DateTime _cachedWriteUtc = DateTime.MinValue;
    private long _cachedLength = -1;

    private readonly object _cpuLock = new();
    private int _lastPid;
    private TimeSpan _lastCpuTotal = TimeSpan.Zero;
    private DateTime _lastCpuSampleUtc = DateTime.MinValue;
    private double _lastCpuPercent;

    public BridgeProxyClient(string projectRoot, DiskDataReader diskReader)
    {
        _projectRoot = projectRoot;
        _diskReader = diskReader;

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseProxy = false,
            AllowAutoRedirect = false
        };

        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string? GetCurrentBridgeToken()
    {
        return GetEndpoint(forceReload: false)?.Token;
    }

    public async Task<BridgeStatusResult> PollStatusAsync(CancellationToken ct)
    {
        var ep = GetEndpoint(forceReload: false);
        if (ep == null)
        {
            return new BridgeStatusResult { Connected = false, HardOffline = true };
        }

        // Проверяем процесс до сетевого запроса: если valheim_server уже закрыт, сразу OFFLINE
        var procMetrics = SampleProcessMetrics(ep.Pid, out bool processAlive);
        if (!processAlive)
        {
            return new BridgeStatusResult { Connected = false, HardOffline = true };
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = CreateRequest(HttpMethod.Get, ep, "/status", null);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));

                using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    ep = GetEndpoint(forceReload: true);
                    if (ep == null)
                    {
                        return new BridgeStatusResult { Connected = false, HardOffline = true };
                    }
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return new BridgeStatusResult { Connected = false, HardOffline = false };
                }

                var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var payload = JsonSerializer.Deserialize<BridgeStatusPayload>(body, JsonOpts);
                if (payload == null)
                {
                    return new BridgeStatusResult { Connected = false, HardOffline = false };
                }

                return new BridgeStatusResult
                {
                    Connected = true,
                    HardOffline = false,
                    Status = payload,
                    RamUsedMb = procMetrics.RamUsedMb,
                    CpuPercent = procMetrics.CpuPercent
                };
            }
            catch (HttpRequestException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                if (attempt == 0)
                {
                    var reloaded = GetEndpoint(forceReload: true);
                    if (reloaded != null && ep != null && (reloaded.Port != ep.Port || reloaded.Token != ep.Token))
                    {
                        ep = reloaded;
                        continue;
                    }
                }
                return new BridgeStatusResult { Connected = false, HardOffline = true };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new BridgeStatusResult { Connected = false, HardOffline = false };
            }
            catch
            {
                return new BridgeStatusResult { Connected = false, HardOffline = false };
            }
        }

        return new BridgeStatusResult { Connected = false, HardOffline = true };
    }

    public async Task<BridgeActionPayload> PostActionAsync(string path, object? bodyObj, TimeSpan timeout, CancellationToken ct)
    {
        var ep = GetEndpoint(forceReload: false);
        if (ep == null)
        {
            return new BridgeActionPayload { Ok = false, Error = "bridge_unavailable", Message = "Мост ValheimPanelBridge не обнаружен." };
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                string? json = bodyObj != null ? JsonSerializer.Serialize(bodyObj, JsonOpts) : "{}";
                using var req = CreateRequest(HttpMethod.Post, ep, path, json);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);

                using var resp = await _http.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    ep = GetEndpoint(forceReload: true);
                    if (ep == null)
                    {
                        break;
                    }
                    continue;
                }

                var raw = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var payload = JsonSerializer.Deserialize<BridgeActionPayload>(raw, JsonOpts);
                if (payload != null)
                {
                    return payload;
                }

                return new BridgeActionPayload
                {
                    Ok = resp.IsSuccessStatusCode,
                    Error = resp.IsSuccessStatusCode ? null : $"http_{(int)resp.StatusCode}",
                    Message = resp.IsSuccessStatusCode ? "Выполнено" : "Некорректный ответ от моста"
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new BridgeActionPayload { Ok = false, Error = "timeout", Message = "Таймаут ожидания ответа от моста." };
            }
            catch
            {
                if (attempt == 0)
                {
                    ep = GetEndpoint(forceReload: true);
                    if (ep != null)
                    {
                        continue;
                    }
                }
                return new BridgeActionPayload { Ok = false, Error = "bridge_error", Message = "Сервер недоступен или мост отключён." };
            }
        }

        return new BridgeActionPayload { Ok = false, Error = "bridge_unavailable", Message = "Сервер недоступен или мост отключён." };
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, BridgeEndpointInfo ep, string path, string? jsonBody)
    {
        var uri = new Uri($"http://127.0.0.1:{ep.Port}{path}");
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Add("X-Bridge-Token", ep.Token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (jsonBody != null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return req;
    }

    private BridgeEndpointInfo? GetEndpoint(bool forceReload)
    {
        var path = Path.Combine(_projectRoot, ".cache", "bridge_endpoint.json");
        lock (_endpointLock)
        {
            if (!File.Exists(path))
            {
                _cachedEndpoint = null;
                _cachedWriteUtc = DateTime.MinValue;
                _cachedLength = -1;
                return null;
            }

            try
            {
                var fi = new FileInfo(path);
                if (!forceReload &&
                    _cachedEndpoint != null &&
                    fi.LastWriteTimeUtc == _cachedWriteUtc &&
                    fi.Length == _cachedLength)
                {
                    return _cachedEndpoint;
                }

                _cachedEndpoint = _diskReader.ReadBridgeEndpoint();
                _cachedWriteUtc = fi.LastWriteTimeUtc;
                _cachedLength = fi.Length;
                return _cachedEndpoint;
            }
            catch
            {
                return _cachedEndpoint;
            }
        }
    }

    private (double RamUsedMb, double CpuPercent) SampleProcessMetrics(int pid, out bool alive)
    {
        alive = true;
        if (pid <= 0)
        {
            // Если PID не указан, не блокируем проверку HTTP-моста
            return (0, 0);
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                alive = false;
                return (0, 0);
            }

            if (!proc.ProcessName.Contains("valheim", StringComparison.OrdinalIgnoreCase))
            {
                // Защита от переиспользования PID другим процессом Windows
                alive = false;
                return (0, 0);
            }

            double ramMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 0);
            double cpuPct = 0;

            var now = DateTime.UtcNow;
            var totalCpu = proc.TotalProcessorTime;

            lock (_cpuLock)
            {
                if (_lastPid == pid)
                {
                    double dtMs = (now - _lastCpuSampleUtc).TotalMilliseconds;
                    if (dtMs >= 500)
                    {
                        double cpuDeltaMs = (totalCpu - _lastCpuTotal).TotalMilliseconds;
                        cpuPct = Math.Clamp(cpuDeltaMs / (dtMs * Environment.ProcessorCount) * 100.0, 0.0, 100.0);
                        cpuPct = Math.Round(cpuPct, 1);
                        _lastCpuTotal = totalCpu;
                        _lastCpuSampleUtc = now;
                        _lastCpuPercent = cpuPct;
                    }
                    else
                    {
                        cpuPct = _lastCpuPercent;
                    }
                }
                else
                {
                    _lastPid = pid;
                    _lastCpuTotal = totalCpu;
                    _lastCpuSampleUtc = now;
                    _lastCpuPercent = 0;
                }
            }

            return (ramMb, cpuPct);
        }
        catch
        {
            alive = false;
            return (0, 0);
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
