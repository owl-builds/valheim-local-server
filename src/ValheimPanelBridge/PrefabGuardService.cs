using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Защита сохранения мира Valheim 1.0 от тихого удаления модовых построек и существ при незагрузке мода.
    /// Сравнивает загруженные BepInEx-плагины и префабы ZNetScene.m_namedPrefabs с эталоном .prefab_lock.json.
    /// </summary>
    internal static class PrefabGuardService
    {
        private sealed class PluginEntry
        {
            public string Guid;
            public string Name;
            public string Version;
        }

        private sealed class LockData
        {
            public int SchemaVersion = 1;
            public string WorldName = "";
            public string UpdatedUtc = "";
            public List<PluginEntry> Plugins = new List<PluginEntry>();
            public List<string> Prefabs = new List<string>();
        }

        private static readonly FieldInfo FieldNamedPrefabs = typeof(ZNetScene).GetField("m_namedPrefabs", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldHostSocket = typeof(ZNet).GetField("m_hostSocket", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly object StateLock = new object();

        private static ManualLogSource _logger;
        private static string _toolsRoot = "";
        private static bool _initializedForWorld;
        private static string _initializedWorldName = "";
        private static float _nextCheckTime;
        private static float _nextBlockLogTime;
        private static int _forceSaveDepth;

        private static string _guardStatus = "PENDING";
        private static bool _guardTripped;
        private static string _worldName = "";
        private static int _totalPrefabs;
        private static int _baselinePrefabs;
        private static List<PluginEntry> _missingPlugins = new List<PluginEntry>();
        private static List<string> _missingPrefabSamples = new List<string>();
        private static int _missingPrefabsCount;
        private static string _lockFilePath = "";
        private static string _updatedUtc = "";

        public static bool GuardTripped
        {
            get
            {
                lock (StateLock) { return _guardTripped; }
            }
        }

        public static int MissingPrefabsCount
        {
            get
            {
                lock (StateLock) { return _missingPrefabsCount; }
            }
        }

        public static int MissingPluginsCount
        {
            get
            {
                lock (StateLock) { return _missingPlugins.Count; }
            }
        }

        public static bool IsForceSaveActive
        {
            get { return System.Threading.Volatile.Read(ref _forceSaveDepth) > 0; }
        }

        public static IDisposable EnterForceSaveScope()
        {
            System.Threading.Interlocked.Increment(ref _forceSaveDepth);
            return new ForceSaveScopeToken();
        }

        private sealed class ForceSaveScopeToken : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    System.Threading.Interlocked.Decrement(ref _forceSaveDepth);
                }
            }
        }

        public static void Initialize(ManualLogSource logger, string toolsRoot)
        {
            _logger = logger;
            _toolsRoot = toolsRoot ?? "";
            ResetState();
        }

        private static void ResetState()
        {
            lock (StateLock)
            {
                _initializedForWorld = false;
                _initializedWorldName = "";
                _guardStatus = "PENDING";
                _guardTripped = false;
                _worldName = "";
                _totalPrefabs = 0;
                _baselinePrefabs = 0;
                _missingPlugins = new List<PluginEntry>();
                _missingPrefabSamples = new List<string>();
                _missingPrefabsCount = 0;
                _lockFilePath = "";
                _updatedUtc = "";
            }
        }

        /// <summary>
        /// Вызывается из Plugin.Update() в главном потоке Unity. Однократно сверяет состав префабов после готовности мира.
        /// </summary>
        public static void Tick()
        {
            float now = Time.unscaledTime;
            if (now < _nextCheckTime) return;
            _nextCheckTime = now + 1.0f;

            var znet = ZNet.instance;
            var scene = ZNetScene.instance;
            if (znet == null || scene == null || znet.HaveStopped) return;

            var world = znet.GetWorld();
            if (world == null) return;

            string currentWorldName = znet.GetWorldName() ?? "";
            if (string.IsNullOrEmpty(currentWorldName)) return;

            if (_initializedForWorld && string.Equals(_initializedWorldName, currentWorldName, StringComparison.OrdinalIgnoreCase))
                return;

            // Дожидаемся открытия сокета хоста и наполнения словаря префабов сцены.
            if (!IsHostSocketOpen(znet)) return;

            var namedPrefabs = GetNamedPrefabsSafe(scene);
            if (namedPrefabs == null || namedPrefabs.Count <= 100) return;

            RunInitialAudit(world, currentWorldName, namedPrefabs);
        }

        public static bool ShouldBlockSave(string methodName)
        {
            if (IsForceSaveActive) return false;

            bool tripped;
            int missingCount;
            lock (StateLock)
            {
                tripped = _guardTripped;
                missingCount = _missingPrefabsCount;
            }

            if (!tripped) return false;

            float now = Time.unscaledTime;
            if (now >= _nextBlockLogTime)
            {
                _nextBlockLogTime = now + 5.0f;
                string msg = string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [PREFAB GUARD] Автосохранение заблокировано ({0}): пропало {1} префабов! Подтвердите новый эталон в панели или восстановите мод.",
                    methodName,
                    missingCount);
                _logger?.LogError(msg);
            }
            return true;
        }

        public static Dictionary<string, object> GetAuditSnapshot()
        {
            lock (StateLock)
            {
                var missingPluginsJson = new List<Dictionary<string, object>>(_missingPlugins.Count);
                for (int i = 0; i < _missingPlugins.Count; i++)
                {
                    var p = _missingPlugins[i];
                    missingPluginsJson.Add(new Dictionary<string, object>
                    {
                        { "guid", p.Guid ?? "" },
                        { "name", p.Name ?? "" },
                        { "version", p.Version ?? "" }
                    });
                }

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "guardStatus", _guardStatus },
                    { "guardTripped", _guardTripped },
                    { "worldName", _worldName },
                    { "totalPrefabs", _totalPrefabs },
                    { "baselinePrefabs", _baselinePrefabs },
                    { "missingPrefabsCount", _missingPrefabsCount },
                    { "missingPluginsCount", _missingPlugins.Count },
                    { "missingPlugins", missingPluginsJson },
                    { "missingPrefabSamples", new List<string>(_missingPrefabSamples) },
                    { "lockFilePath", _lockFilePath },
                    { "updatedUtc", _updatedUtc }
                };
            }
        }

        public static Dictionary<string, object> AcceptCurrentBaseline()
        {
            var znet = ZNet.instance;
            var scene = ZNetScene.instance;
            if (znet == null || scene == null || znet.HaveStopped)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "ZNet или ZNetScene ещё не готовы" }
                };
            }

            var world = znet.GetWorld();
            if (world == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Мир ещё не загружен" }
                };
            }

            string worldName = znet.GetWorldName() ?? "";
            var namedPrefabs = GetNamedPrefabsSafe(scene);
            if (namedPrefabs == null || namedPrefabs.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Словарь префабов ZNetScene пуст" }
                };
            }

            var currentPrefabs = CollectSortedPrefabNames(namedPrefabs);
            var currentPlugins = CollectLoadedPlugins();
            string utcNow = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            var data = new LockData
            {
                SchemaVersion = 1,
                WorldName = worldName,
                UpdatedUtc = utcNow,
                Plugins = currentPlugins,
                Prefabs = currentPrefabs
            };

            string savedPath = SaveLockData(world, worldName, data);

            lock (StateLock)
            {
                _initializedForWorld = true;
                _initializedWorldName = worldName;
                _guardStatus = "OK_ACCEPTED";
                _guardTripped = false;
                _worldName = worldName;
                _totalPrefabs = currentPrefabs.Count;
                _baselinePrefabs = currentPrefabs.Count;
                _missingPrefabsCount = 0;
                _missingPlugins = new List<PluginEntry>();
                _missingPrefabSamples = new List<string>();
                _lockFilePath = savedPath;
                _updatedUtc = utcNow;
            }

            _logger?.LogInfo(string.Format(
                CultureInfo.InvariantCulture,
                "[ValheimPanelBridge] [PREFAB GUARD] Новый эталон принят для мира '{0}': {1} префабов, {2} плагинов ({3})",
                worldName,
                currentPrefabs.Count,
                currentPlugins.Count,
                savedPath));

            var resp = GetAuditSnapshot();
            resp["message"] = string.Format(
                CultureInfo.InvariantCulture,
                "Новый эталон принят: {0} префабов, {1} плагинов",
                currentPrefabs.Count,
                currentPlugins.Count);
            return resp;
        }

        private static void RunInitialAudit(World world, string worldName, Dictionary<int, GameObject> namedPrefabs)
        {
            var currentPrefabs = CollectSortedPrefabNames(namedPrefabs);
            var currentPrefabSet = new HashSet<string>(currentPrefabs, StringComparer.Ordinal);
            var currentPlugins = CollectLoadedPlugins();
            var currentPluginMap = new Dictionary<string, PluginEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < currentPlugins.Count; i++)
            {
                var p = currentPlugins[i];
                if (!string.IsNullOrEmpty(p.Guid))
                    currentPluginMap[p.Guid] = p;
            }

            string existingPath = FindExistingLockPath(world, worldName);
            LockData baseline = null;
            if (!string.IsNullOrEmpty(existingPath))
            {
                baseline = LoadLockData(existingPath);
            }

            if (baseline == null)
            {
                string utcNow = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                var fresh = new LockData
                {
                    SchemaVersion = 1,
                    WorldName = worldName,
                    UpdatedUtc = utcNow,
                    Plugins = currentPlugins,
                    Prefabs = currentPrefabs
                };
                string savedPath = SaveLockData(world, worldName, fresh);

                lock (StateLock)
                {
                    _initializedForWorld = true;
                    _initializedWorldName = worldName;
                    _guardStatus = "OK_INITIALIZED";
                    _guardTripped = false;
                    _worldName = worldName;
                    _totalPrefabs = currentPrefabs.Count;
                    _baselinePrefabs = currentPrefabs.Count;
                    _missingPrefabsCount = 0;
                    _missingPlugins = new List<PluginEntry>();
                    _missingPrefabSamples = new List<string>();
                    _lockFilePath = savedPath;
                    _updatedUtc = utcNow;
                }

                _logger?.LogInfo(string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [PREFAB GUARD] Создан первичный эталон для мира '{0}': {1} префабов, {2} плагинов ({3})",
                    worldName,
                    currentPrefabs.Count,
                    currentPlugins.Count,
                    savedPath));
                return;
            }

            var missingPrefabs = new List<string>();
            var baselineSet = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < baseline.Prefabs.Count; i++)
            {
                string name = baseline.Prefabs[i];
                if (string.IsNullOrEmpty(name)) continue;
                if (!baselineSet.Add(name)) continue;
                if (!currentPrefabSet.Contains(name))
                    missingPrefabs.Add(name);
            }

            var missingPlugins = new List<PluginEntry>();
            for (int i = 0; i < baseline.Plugins.Count; i++)
            {
                var bp = baseline.Plugins[i];
                if (bp == null || string.IsNullOrEmpty(bp.Guid)) continue;
                if (string.Equals(bp.Guid, Plugin.PluginGuid, StringComparison.OrdinalIgnoreCase)) continue;
                if (!currentPluginMap.ContainsKey(bp.Guid))
                    missingPlugins.Add(bp);
            }

            if (missingPrefabs.Count > 0)
            {
                missingPrefabs.Sort(StringComparer.Ordinal);
                int sampleCount = Math.Min(30, missingPrefabs.Count);
                var samples = missingPrefabs.GetRange(0, sampleCount);

                lock (StateLock)
                {
                    _initializedForWorld = true;
                    _initializedWorldName = worldName;
                    _guardStatus = "TRIPPED";
                    _guardTripped = true;
                    _worldName = worldName;
                    _totalPrefabs = currentPrefabs.Count;
                    _baselinePrefabs = baselineSet.Count;
                    _missingPrefabsCount = missingPrefabs.Count;
                    _missingPlugins = missingPlugins;
                    _missingPrefabSamples = samples;
                    _lockFilePath = existingPath;
                    _updatedUtc = baseline.UpdatedUtc ?? "";
                }

                _logger?.LogError(string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [PREFAB GUARD] ТРЕВОГА! Мир '{0}': пропало {1} префабов (было {2}, стало {3}), пропало плагинов: {4}. Автосохранение заблокировано!",
                    worldName,
                    missingPrefabs.Count,
                    baselineSet.Count,
                    currentPrefabs.Count,
                    missingPlugins.Count));
                return;
            }

            bool hasNewPrefabs = false;
            for (int i = 0; i < currentPrefabs.Count; i++)
            {
                if (!baselineSet.Contains(currentPrefabs[i]))
                {
                    hasNewPrefabs = true;
                    break;
                }
            }

            bool pluginsChanged = HavePluginsChanged(baseline.Plugins, currentPlugins);
            string updatedUtc = baseline.UpdatedUtc ?? "";
            string finalPath = existingPath;

            if (hasNewPrefabs || pluginsChanged)
            {
                updatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                var updated = new LockData
                {
                    SchemaVersion = 1,
                    WorldName = worldName,
                    UpdatedUtc = updatedUtc,
                    Plugins = currentPlugins,
                    Prefabs = currentPrefabs
                };
                finalPath = SaveLockData(world, worldName, updated);
                _logger?.LogInfo(string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [PREFAB GUARD] Эталон мира '{0}' обновлён: {1} префабов (было {2}), {3} плагинов",
                    worldName,
                    currentPrefabs.Count,
                    baselineSet.Count,
                    currentPlugins.Count));
            }
            else
            {
                _logger?.LogInfo(string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [PREFAB GUARD] Проверка мира '{0}' пройдена: {1} префабов, {2} плагинов",
                    worldName,
                    currentPrefabs.Count,
                    currentPlugins.Count));
            }

            lock (StateLock)
            {
                _initializedForWorld = true;
                _initializedWorldName = worldName;
                _guardStatus = "OK";
                _guardTripped = false;
                _worldName = worldName;
                _totalPrefabs = currentPrefabs.Count;
                _baselinePrefabs = currentPrefabs.Count;
                _missingPrefabsCount = 0;
                _missingPlugins = new List<PluginEntry>();
                _missingPrefabSamples = new List<string>();
                _lockFilePath = finalPath;
                _updatedUtc = updatedUtc;
            }
        }

        private static bool HavePluginsChanged(List<PluginEntry> oldList, List<PluginEntry> newList)
        {
            if (oldList.Count != newList.Count) return true;
            var oldMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < oldList.Count; i++)
            {
                var p = oldList[i];
                if (p == null || string.IsNullOrEmpty(p.Guid)) continue;
                oldMap[p.Guid] = p.Version ?? "";
            }

            for (int i = 0; i < newList.Count; i++)
            {
                var p = newList[i];
                if (p == null || string.IsNullOrEmpty(p.Guid)) continue;
                if (!oldMap.TryGetValue(p.Guid, out string oldVer)) return true;
                if (!string.Equals(oldVer, p.Version ?? "", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool IsHostSocketOpen(ZNet znet)
        {
            if (znet == null || FieldHostSocket == null) return false;
            try
            {
                return FieldHostSocket.GetValue(znet) != null;
            }
            catch
            {
                return false;
            }
        }

        private static Dictionary<int, GameObject> GetNamedPrefabsSafe(ZNetScene scene)
        {
            if (scene == null || FieldNamedPrefabs == null) return null;
            try
            {
                return FieldNamedPrefabs.GetValue(scene) as Dictionary<int, GameObject>;
            }
            catch
            {
                return null;
            }
        }

        private static List<string> CollectSortedPrefabNames(Dictionary<int, GameObject> namedPrefabs)
        {
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in namedPrefabs)
            {
                var go = kv.Value;
                if (go == null) continue;
                string name = go.name;
                if (!string.IsNullOrEmpty(name))
                    unique.Add(name);
            }
            var list = new List<string>(unique);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        private static List<PluginEntry> CollectLoadedPlugins()
        {
            var list = new List<PluginEntry>();
            try
            {
                var infos = Chainloader.PluginInfos;
                if (infos != null)
                {
                    foreach (var kv in infos)
                    {
                        var info = kv.Value;
                        if (info == null || info.Metadata == null) continue;
                        string guid = info.Metadata.GUID ?? "";
                        if (string.IsNullOrEmpty(guid)) continue;
                        if (string.Equals(guid, Plugin.PluginGuid, StringComparison.OrdinalIgnoreCase)) continue;

                        list.Add(new PluginEntry
                        {
                            Guid = guid,
                            Name = info.Metadata.Name ?? guid,
                            Version = info.Metadata.Version != null ? info.Metadata.Version.ToString() : ""
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [PREFAB GUARD] Ошибка чтения Chainloader.PluginInfos: " + ex.Message);
            }

            list.Sort((a, b) => string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        private static string GetPrimaryLockPath(World world, string worldName)
        {
            if (world == null || string.IsNullOrEmpty(worldName)) return "";
            try
            {
                if (world.m_fileSource == FileHelpers.FileSource.Cloud) return "";
                string saveDir = world.GetSaveDirectory(world.m_fileSource);
                if (string.IsNullOrWhiteSpace(saveDir)) return "";

                string trimmed = saveDir.TrimEnd('\\', '/');
                string leaf = Path.GetFileName(trimmed);
                if (!string.Equals(leaf, worldName, StringComparison.OrdinalIgnoreCase))
                {
                    string nested = Path.Combine(trimmed, worldName);
                    if (Directory.Exists(nested))
                        trimmed = nested;
                }

                return Path.Combine(trimmed, ".prefab_lock.json");
            }
            catch
            {
                return "";
            }
        }

        private static string GetFallbackLockPath(string worldName)
        {
            string safeWorld = SanitizeFileName(string.IsNullOrEmpty(worldName) ? "unknown" : worldName);
            string baseRoot = string.IsNullOrEmpty(_toolsRoot) ? Directory.GetCurrentDirectory() : _toolsRoot;
            return Path.Combine(baseRoot, "logs", "prefab_locks", safeWorld + ".prefab_lock.json");
        }

        private static string FindExistingLockPath(World world, string worldName)
        {
            string primary = GetPrimaryLockPath(world, worldName);
            if (!string.IsNullOrEmpty(primary) && File.Exists(primary))
                return primary;

            string fallback = GetFallbackLockPath(worldName);
            if (!string.IsNullOrEmpty(fallback) && File.Exists(fallback))
                return fallback;

            return "";
        }

        private static string SaveLockData(World world, string worldName, LockData data)
        {
            var pluginsJson = new List<Dictionary<string, object>>(data.Plugins.Count);
            for (int i = 0; i < data.Plugins.Count; i++)
            {
                var p = data.Plugins[i];
                pluginsJson.Add(new Dictionary<string, object>
                {
                    { "guid", p.Guid ?? "" },
                    { "name", p.Name ?? "" },
                    { "version", p.Version ?? "" }
                });
            }

            var payload = new Dictionary<string, object>
            {
                { "schemaVersion", data.SchemaVersion },
                { "worldName", data.WorldName ?? "" },
                { "updatedUtc", data.UpdatedUtc ?? "" },
                { "prefabCount", data.Prefabs.Count },
                { "pluginCount", data.Plugins.Count },
                { "plugins", pluginsJson },
                { "prefabs", data.Prefabs }
            };

            string json = MiniJson.Serialize(payload);
            string primary = GetPrimaryLockPath(world, worldName);
            if (!string.IsNullOrEmpty(primary))
            {
                try
                {
                    WriteFileAtomic(primary, json);
                    return primary;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("[ValheimPanelBridge] [PREFAB GUARD] Не удалось записать эталон рядом с миром, использую фолбэк: " + ex.Message);
                }
            }

            string fallback = GetFallbackLockPath(worldName);
            WriteFileAtomic(fallback, json);
            return fallback;
        }

        private static void WriteFileAtomic(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static string SanitizeFileName(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (c == invalid[j]) { bad = true; break; }
                }
                sb.Append(bad ? '_' : c);
            }
            return sb.ToString();
        }

        private static LockData LoadLockData(string path)
        {
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                object parsed = SimpleJsonReader.Parse(json);
                var root = parsed as Dictionary<string, object>;
                if (root == null) return null;

                var data = new LockData();
                data.WorldName = GetString(root, "worldName");
                data.UpdatedUtc = GetString(root, "updatedUtc");

                if (root.TryGetValue("plugins", out object pluginsObj) && pluginsObj is List<object> pluginsList)
                {
                    for (int i = 0; i < pluginsList.Count; i++)
                    {
                        var pd = pluginsList[i] as Dictionary<string, object>;
                        if (pd == null) continue;
                        data.Plugins.Add(new PluginEntry
                        {
                            Guid = GetString(pd, "guid"),
                            Name = GetString(pd, "name"),
                            Version = GetString(pd, "version")
                        });
                    }
                }

                if (root.TryGetValue("prefabs", out object prefabsObj) && prefabsObj is List<object> prefabsList)
                {
                    for (int i = 0; i < prefabsList.Count; i++)
                    {
                        var s = prefabsList[i] as string;
                        if (!string.IsNullOrEmpty(s))
                            data.Prefabs.Add(s);
                    }
                }

                return data;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [PREFAB GUARD] Не удалось прочитать эталон '" + path + "': " + ex.Message);
                return null;
            }
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null) return "";
            return Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        }

        /// <summary>
        /// Компактный рекурсивный JSON-парсер для чтения .prefab_lock.json с вложенными массивами и объектами (C# 7.3).
        /// </summary>
        internal static class SimpleJsonReader
        {
            public static object Parse(string json)
            {
                if (string.IsNullOrWhiteSpace(json)) return null;
                int index = 0;
                return ParseValue(json, ref index);
            }

            private static object ParseValue(string s, ref int i)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) return null;

                char c = s[i];
                if (c == '{') return ParseObject(s, ref i);
                if (c == '[') return ParseArray(s, ref i);
                if (c == '"') return ParseString(s, ref i);
                if (c == 't' && MatchLiteral(s, ref i, "true")) return true;
                if (c == 'f' && MatchLiteral(s, ref i, "false")) return false;
                if (c == 'n' && MatchLiteral(s, ref i, "null")) return null;
                return ParseNumber(s, ref i);
            }

            private static Dictionary<string, object> ParseObject(string s, ref int i)
            {
                var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                i++; // '{'
                while (i < s.Length)
                {
                    SkipWs(s, ref i);
                    if (i >= s.Length) break;
                    if (s[i] == '}') { i++; break; }
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] != '"') break;

                    string key = ParseString(s, ref i);
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != ':') break;
                    i++;
                    object val = ParseValue(s, ref i);
                    dict[key] = val;
                }
                return dict;
            }

            private static List<object> ParseArray(string s, ref int i)
            {
                var list = new List<object>();
                i++; // '['
                while (i < s.Length)
                {
                    SkipWs(s, ref i);
                    if (i >= s.Length) break;
                    if (s[i] == ']') { i++; break; }
                    if (s[i] == ',') { i++; continue; }
                    list.Add(ParseValue(s, ref i));
                }
                return list;
            }

            private static string ParseString(string s, ref int i)
            {
                var sb = new StringBuilder();
                if (i >= s.Length || s[i] != '"') return "";
                i++;
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') break;
                    if (c == '\\' && i < s.Length)
                    {
                        char e = s[i++];
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (i + 4 <= s.Length)
                                {
                                    string hex = s.Substring(i, 4);
                                    if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                        sb.Append((char)code);
                                    i += 4;
                                }
                                break;
                            default: sb.Append(e); break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            private static object ParseNumber(string s, ref int i)
            {
                int start = i;
                while (i < s.Length)
                {
                    char c = s[i];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                        i++;
                    else
                        break;
                }
                if (i == start) return null;
                string token = s.Substring(start, i - start);
                if (token.IndexOf('.') >= 0 || token.IndexOf('e') >= 0 || token.IndexOf('E') >= 0)
                {
                    if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        return dv;
                }
                else
                {
                    if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv))
                        return lv;
                }
                return token;
            }

            private static bool MatchLiteral(string s, ref int i, string literal)
            {
                if (i + literal.Length > s.Length) return false;
                if (string.Compare(s, i, literal, 0, literal.Length, StringComparison.Ordinal) != 0) return false;
                i += literal.Length;
                return true;
            }

            private static void SkipWs(string s, ref int i)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            }
        }
    }

    [HarmonyPatch(typeof(ZNet), nameof(ZNet.Save), new Type[] { typeof(bool), typeof(bool), typeof(bool) })]
    internal static class ZNetSaveGuardPatch
    {
        private static bool Prefix()
        {
            return !PrefabGuardService.ShouldBlockSave("ZNet.Save");
        }
    }

    [HarmonyPatch(typeof(ZNet), "SaveWorld", new Type[] { typeof(bool) })]
    internal static class ZNetSaveWorldGuardPatch
    {
        private static bool Prefix()
        {
            return !PrefabGuardService.ShouldBlockSave("ZNet.SaveWorld");
        }
    }
}
