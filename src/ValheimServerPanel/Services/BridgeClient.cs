using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// HTTP-клиент к локальному серверному мосту ValheimPanelBridge (строго 127.0.0.1 + X-Bridge-Token).
    /// </summary>
    public sealed class BridgeClient : IDisposable
    {
        private readonly string _endpointPath;
        private readonly HttpClient _http;
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public BridgeClient(string toolsRoot)
        {
            _endpointPath = Path.Combine(toolsRoot, ".cache", "bridge_endpoint.json");
            _http = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        public BridgeEndpoint? TryReadEndpoint()
        {
            try
            {
                if (!File.Exists(_endpointPath)) return null;
                string txt = File.ReadAllText(_endpointPath, Encoding.UTF8);
                var ep = JsonSerializer.Deserialize<BridgeEndpoint>(txt, JsonOpts);
                if (ep == null || ep.Port <= 0 || string.IsNullOrEmpty(ep.Token)) return null;

                // Проверяем, жив ли процесс моста
                try
                {
                    using var p = Process.GetProcessById(ep.Pid);
                    if (p.HasExited) return null;
                }
                catch
                {
                    return null;
                }

                return ep;
            }
            catch
            {
                return null;
            }
        }

        public async Task<BridgeStatusResponse?> GetStatusAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null) return null;

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ep.Host}:{ep.Port}/status");
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeStatusResponse>(body, JsonOpts);
            }
            catch
            {
                return null;
            }
        }

        public async Task<BridgeSaveResponse> SaveWorldAsync(bool force = false, CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgeSaveResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен (сервер не онлайн или мост не загружен)." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(60));
                string payload = force ? "{\"force\":true}" : "{}";
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/save")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeSaveResponse>(body, JsonOpts)
                    ?? new BridgeSaveResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeSaveResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<BridgePrefabAuditResponse> GetPrefabAuditAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgePrefabAuditResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ep.Host}:{ep.Port}/prefab-audit");
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgePrefabAuditResponse>(body, JsonOpts)
                    ?? new BridgePrefabAuditResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgePrefabAuditResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<BridgePrefabAuditResponse> AcceptPrefabBaselineAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgePrefabAuditResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/prefab-accept")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgePrefabAuditResponse>(body, JsonOpts)
                    ?? new BridgePrefabAuditResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgePrefabAuditResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<BridgeRescueCardsResponse> GetRescueCardsAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgeRescueCardsResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ep.Host}:{ep.Port}/rescue-cards");
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeRescueCardsResponse>(body, JsonOpts)
                    ?? new BridgeRescueCardsResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeRescueCardsResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<BridgeCommandResponse> SendCommandAsync(string command, CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgeCommandResponse { Ok = false, Command = command, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                string payload = JsonSerializer.Serialize(new { command });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/command")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeCommandResponse>(body, JsonOpts)
                    ?? new BridgeCommandResponse { Ok = false, Command = command, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeCommandResponse { Ok = false, Command = command, Error = ex.Message };
            }
        }

        public async Task<BridgeCommandResponse> ModerationAsync(string action, string target, CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgeCommandResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                string payload = JsonSerializer.Serialize(new { target });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/{action}")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeCommandResponse>(body, JsonOpts)
                    ?? new BridgeCommandResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeCommandResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<BridgeGcResponse> RunGcAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null)
                return new BridgeGcResponse { Ok = false, Error = "Мост ValheimPanelBridge недоступен." };

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/gc")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeGcResponse>(body, JsonOpts)
                    ?? new BridgeGcResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeGcResponse { Ok = false, Error = ex.Message };
            }
        }

        public async Task<bool> ReloadAccessListsAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null) return false;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/reload-lists")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<ChronicleSnapshot?> GetChronicleTodayAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null) return null;

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{ep.Host}:{ep.Port}/chronicle/today");
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<ChronicleSnapshot>(body, JsonOpts);
            }
            catch
            {
                return null;
            }
        }

        public async Task<BridgeChronicleRolloverResponse?> RolloverChronicleAsync(CancellationToken ct = default)
        {
            var ep = TryReadEndpoint();
            if (ep == null) return null;

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{ep.Host}:{ep.Port}/chronicle/rollover")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Bridge-Token", ep.Token);
                using var resp = await _http.SendAsync(req, cts.Token);
                string body = await resp.Content.ReadAsStringAsync(cts.Token);
                return JsonSerializer.Deserialize<BridgeChronicleRolloverResponse>(body, JsonOpts)
                    ?? new BridgeChronicleRolloverResponse { Ok = false, Error = "Пустой ответ моста" };
            }
            catch (Exception ex)
            {
                return new BridgeChronicleRolloverResponse { Ok = false, Error = ex.Message };
            }
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }
}
