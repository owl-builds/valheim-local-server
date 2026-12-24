using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.valheimservertools.panelbridge";
        public const string PluginName = "ValheimPanelBridge";
        public const string PluginVersion = "1.4.2";

        private const double TickWindowSeconds = 1.8;
        private const int TickBufferCapacity = 512;

        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private readonly double[] _tickSamples = new double[TickBufferCapacity];
        private int _tickHead;
        private int _tickCount;
        private long _lastFixedTimestamp;
        private LocalBridgeHttpServer _httpServer;
        private Harmony _harmony;
        private string _endpointFilePath;
        private string _token;
        private int _pid;
        private double _tickWindowSumSec;
        private double _currentTickRate;
        private double _currentAvgTickMs;
        private double _currentMaxTickMs;

        private void Awake()
        {
            try
            {
                _pid = Process.GetCurrentProcess().Id;
                _token = GenerateSecureToken();
                _endpointFilePath = ResolveEndpointFilePath();
                string toolsRoot = ResolveToolsRoot();
                PrefabGuardService.Initialize(Logger, toolsRoot);
                RescueSaveService.Initialize(Logger, toolsRoot);
                ChronicleTrackerService.Initialize(Logger, toolsRoot);
                RaidGuardService.Initialize(Logger, toolsRoot);

                _harmony = new Harmony(PluginGuid);
                _harmony.PatchAll(typeof(TerminalAddStringPatch));
                _harmony.PatchAll(typeof(ZNetSaveGuardPatch));
                _harmony.PatchAll(typeof(ZNetSaveWorldGuardPatch));
                _harmony.PatchAll(typeof(ZNetDisconnectRescuePatch));
                _harmony.PatchAll(typeof(ZNetShutdownRescuePatch));
                _harmony.PatchAll(typeof(ZNetShutdownWithoutSaveRescuePatch));
                _harmony.PatchAll(typeof(RandEventGuardPatch));

                _httpServer = new LocalBridgeHttpServer(_token, HandleApiRequest, msg => Logger.LogWarning(msg));
                _httpServer.Start(24590);

                WriteEndpointFile();
                Logger.LogInfo($"ValheimPanelBridge {PluginVersion} запущен на 127.0.0.1:{_httpServer.Port} (эндпоинт: {_endpointFilePath})");
            }
            catch (Exception ex)
            {
                Logger.LogError("Не удалось инициализировать ValheimPanelBridge: " + ex);
            }
        }

        private void FixedUpdate()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastFixedTimestamp == 0)
            {
                _lastFixedTimestamp = now;
                return;
            }

            double dt = (double)(now - _lastFixedTimestamp) / Stopwatch.Frequency;
            _lastFixedTimestamp = now;
            if (dt <= 0.00001) return;
            if (dt > 5.0) dt = 5.0;

            if (_tickCount == TickBufferCapacity)
            {
                _tickWindowSumSec -= _tickSamples[_tickHead];
                _tickHead = (_tickHead + 1) % TickBufferCapacity;
                _tickCount--;
            }

            int writeIdx = (_tickHead + _tickCount) % TickBufferCapacity;
            _tickSamples[writeIdx] = dt;
            _tickCount++;
            _tickWindowSumSec += dt;

            while (_tickWindowSumSec > TickWindowSeconds && _tickCount > 1)
            {
                _tickWindowSumSec -= _tickSamples[_tickHead];
                _tickHead = (_tickHead + 1) % TickBufferCapacity;
                _tickCount--;
            }

            if (_tickCount > 0 && _tickWindowSumSec > 0.0001)
            {
                _currentTickRate = _tickCount / _tickWindowSumSec;
                _currentAvgTickMs = (_tickWindowSumSec / _tickCount) * 1000.0;

                double maxDt = 0.0;
                for (int i = 0; i < _tickCount; i++)
                {
                    double sample = _tickSamples[(_tickHead + i) % TickBufferCapacity];
                    if (sample > maxDt) maxDt = sample;
                }
                _currentMaxTickMs = maxDt * 1000.0;
            }
        }

        private void Update()
        {
            try
            {
                PrefabGuardService.Tick();
            }
            catch (Exception ex)
            {
                Logger.LogError("Ошибка PrefabGuardService.Tick: " + ex.Message);
            }

            try
            {
                RescueSaveService.Tick();
            }
            catch (Exception ex)
            {
                Logger.LogError("Ошибка RescueSaveService.Tick: " + ex.Message);
            }

            try
            {
                ChronicleTrackerService.Tick();
            }
            catch (Exception ex)
            {
                Logger.LogError("Ошибка ChronicleTrackerService.Tick: " + ex.Message);
            }

            int processed = 0;
            while (processed < 32 && _mainThreadQueue.TryDequeue(out Action action))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Logger.LogError("Ошибка задачи в очереди главного потока ValheimPanelBridge: " + ex);
                }
                processed++;
            }
        }

        private void OnDestroy()
        {
            try { ChronicleTrackerService.Shutdown(); } catch { }
            try { RescueSaveService.Shutdown(); } catch { }
            try { _httpServer?.Dispose(); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
            CleanupEndpointFile();
        }

        private Tuple<int, object> HandleApiRequest(string method, string path, string query, string body)
        {
            string normPath = (path ?? "/").TrimEnd('/').ToLowerInvariant();
            if (string.IsNullOrEmpty(normPath)) normPath = "/";

            if (method == "GET" && normPath == "/status")
            {
                double tickRate = _currentTickRate;
                double avgTickMs = _currentAvgTickMs;
                double maxTickMs = _currentMaxTickMs;
                return ExecuteOnMainThread(() => BridgeActions.GetStatus(tickRate, avgTickMs, maxTickMs), 10000);
            }

            if (method == "POST" && normPath == "/gc")
            {
                return ExecuteOnMainThread(() => BridgeActions.RunGarbageCollect(), 15000);
            }

            if (method == "POST" && normPath == "/save")
            {
                var data = MiniJson.ParseFlatObject(body);
                bool force = data.TryGetValue("force", out string forceVal) &&
                             string.Equals(forceVal, "true", StringComparison.OrdinalIgnoreCase);
                return ExecuteOnMainThread(() => BridgeActions.SaveWorld(force), 60000);
            }

            if (method == "GET" && normPath == "/prefab-audit")
            {
                return ExecuteOnMainThread(() => PrefabGuardService.GetAuditSnapshot(), 10000);
            }

            if (method == "POST" && normPath == "/prefab-accept")
            {
                return ExecuteOnMainThread(() => PrefabGuardService.AcceptCurrentBaseline(), 15000);
            }

            if (method == "GET" && normPath == "/rescue-cards")
            {
                return ExecuteOnMainThread(() => RescueSaveService.GetRecentCardsResponse(20), 10000);
            }

            if (method == "POST" && normPath == "/command")
            {
                var data = MiniJson.ParseFlatObject(body);
                data.TryGetValue("command", out string cmd);
                return ExecuteOnMainThread(() => BridgeActions.RunCommand(cmd), 25000);
            }

            if (method == "POST" && (normPath == "/kick" || normPath == "/ban" || normPath == "/unban"))
            {
                var data = MiniJson.ParseFlatObject(body);
                if (!data.TryGetValue("target", out string target) || string.IsNullOrEmpty(target))
                    data.TryGetValue("player", out target);
                string action = normPath.Substring(1);
                return ExecuteOnMainThread(() => BridgeActions.ModerationAction(action, target), 10000);
            }

            if (method == "POST" && normPath == "/reload-lists")
            {
                return ExecuteOnMainThread(() => BridgeActions.ReloadAccessLists(), 10000);
            }

            if (method == "GET" && normPath == "/chronicle/today")
            {
                return ExecuteOnMainThread(() => ChronicleTrackerService.GetTodaySnapshot(), 15000);
            }

            if (method == "POST" && normPath == "/chronicle/rollover")
            {
                return ExecuteOnMainThread(() => ChronicleTrackerService.RolloverDay(), 20000);
            }

            return Tuple.Create<int, object>(404, new Dictionary<string, object>
            {
                { "ok", false },
                { "error", "Unknown endpoint: " + method + " " + path }
            });
        }

        private Tuple<int, object> ExecuteOnMainThread(Func<Dictionary<string, object>> work, int timeoutMs)
        {
            Dictionary<string, object> result = null;
            Exception capturedEx = null;
            using (var done = new ManualResetEventSlim(false))
            {
                _mainThreadQueue.Enqueue(() =>
                {
                    try
                    {
                        result = work();
                    }
                    catch (Exception ex)
                    {
                        capturedEx = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                });

                if (!done.Wait(timeoutMs))
                {
                    return Tuple.Create<int, object>(503, new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", "Таймаут ожидания главного потока Unity (" + timeoutMs + " мс)" }
                    });
                }
            }

            if (capturedEx != null)
            {
                return Tuple.Create<int, object>(500, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", capturedEx.Message }
                });
            }

            return Tuple.Create<int, object>(200, result ?? new Dictionary<string, object> { { "ok", false } });
        }

        private string ResolveToolsRoot()
        {
            // Ожидаемое расположение DLL: <ToolsRoot>\server_bepinex\plugins\_ValheimPanelBridge\ValheimPanelBridge.dll
            string dllDir = Path.GetDirectoryName(Info.Location) ?? Paths.PluginPath;
            string bepRoot = Paths.BepInExRootPath;
            string toolsRoot = Path.GetDirectoryName(bepRoot.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(toolsRoot))
                toolsRoot = Path.GetFullPath(Path.Combine(dllDir, "..", "..", ".."));
            return toolsRoot;
        }

        private string ResolveEndpointFilePath()
        {
            string toolsRoot = ResolveToolsRoot();
            string cacheDir = Path.Combine(toolsRoot, ".cache");
            Directory.CreateDirectory(cacheDir);
            return Path.Combine(cacheDir, "bridge_endpoint.json");
        }

        private void WriteEndpointFile()
        {
            var obj = new Dictionary<string, object>
            {
                { "host", "127.0.0.1" },
                { "port", _httpServer.Port },
                { "token", _token },
                { "pid", _pid },
                { "version", PluginVersion },
                { "startedUtc", DateTime.UtcNow.ToString("o") }
            };
            string json = MiniJson.Serialize(obj);
            string tmp = _endpointFilePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(_endpointFilePath)) File.Delete(_endpointFilePath);
            File.Move(tmp, _endpointFilePath);
        }

        private void CleanupEndpointFile()
        {
            try
            {
                if (string.IsNullOrEmpty(_endpointFilePath) || !File.Exists(_endpointFilePath)) return;
                string txt = File.ReadAllText(_endpointFilePath, Encoding.UTF8);
                var data = MiniJson.ParseFlatObject(txt);
                if (data.TryGetValue("pid", out string pidStr) && int.TryParse(pidStr, out int filePid) && filePid == _pid)
                {
                    File.Delete(_endpointFilePath);
                }
            }
            catch { }
        }

        private static string GenerateSecureToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(64);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
