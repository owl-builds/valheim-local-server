using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Сборщик суточной хроники мира Valheim (онлайн игроков, дельты построек/объектов по ZDO, рейды, смерти, боссы).
    /// Вся работа с объектами Unity/Valheim выполняется строго в главном потоке.
    /// </summary>
    internal static class ChronicleTrackerService
    {
        [Flags]
        private enum PrefabFlags
        {
            None = 0,
            Piece = 1,
            Container = 2,
            Portal = 4,
            Ship = 8,
            Plant = 16,
            TombStone = 32
        }

        private sealed class WorldCounts
        {
            public int BuiltPieces;
            public int Containers;
            public int Portals;
            public int Ships;
            public int Plants;
            public int TotalObjects;

            public WorldCounts Clone()
            {
                return new WorldCounts
                {
                    BuiltPieces = BuiltPieces,
                    Containers = Containers,
                    Portals = Portals,
                    Ships = Ships,
                    Plants = Plants,
                    TotalObjects = TotalObjects
                };
            }

            public Dictionary<string, object> ToDict()
            {
                return new Dictionary<string, object>
                {
                    { "builtPieces", BuiltPieces },
                    { "containers", Containers },
                    { "portals", Portals },
                    { "ships", Ships },
                    { "plants", Plants },
                    { "totalObjects", TotalObjects }
                };
            }
        }

        private sealed class PlayerStats
        {
            public string Name = "";
            public double TotalOnlineSeconds;
            public int SessionsCount;
            public string LastSeenUtc = "";
            public bool IsOnline;
        }

        private const int MaxHistoryLines = 90;
        private const int MaxSeenTombstoneUids = 5000;
        private const double SecondTickIntervalSec = 1.0;
        private const double WorldScanIntervalSec = 300.0;
        private const double WorldScanMinThrottleSec = 5.0;
        private const double SaveIntervalSec = 60.0;
        private const double MaxOnlineDeltaSec = 10.0;

        private static readonly FieldInfo FieldObjectsById = typeof(ZDOMan).GetField("m_objectsByID", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldNamedPrefabs = typeof(ZNetScene).GetField("m_namedPrefabs", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly Dictionary<string, string> RaidNamesRu = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "army_eikthyr", "Эйктюр созывает тварей" },
            { "army_theelder", "Лес шевелится" },
            { "army_bonemass", "Зловоние из болот" },
            { "army_moder", "Холодный ветер с гор" },
            { "army_goblinking", "Орда атакует" },
            { "army_gjall", "Что там вверху?" },
            { "army_seekers", "Они ищут тебя" },
            { "army_charred", "Скрежет костей (Пепельные земли)" },
            { "army_charredspawners", "Натиск обугленных" },
            { "skeletons", "Скелеты в шкафу" },
            { "blobs", "Смрад из болот (слизни)" },
            { "foresttrolls", "Земля трясётся (тролли)" },
            { "wolves", "Тебя выслеживают (волки)" },
            { "surtlings", "Запах серы (суртлинги)" },
            { "bats", "Шорох в ночи (летучие мыши)" },
            { "ghosts", "Пробуждение духов" },
            { "hildirboss1", "Они были братьями в жизни" },
            { "hildirboss2", "Тебя охватил леденящий холод" },
            { "hildirboss3", "Ты чувствуешь запах дыма" }
        };

        private static readonly Dictionary<string, string> BossNamesRu = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "defeated_eikthyr", "Эйктюр" },
            { "defeated_gdking", "Древний" },
            { "defeated_bonemass", "Масса Костей" },
            { "defeated_dragon", "Моудер" },
            { "defeated_goblinking", "Яглут" },
            { "defeated_queen", "Королева" },
            { "defeated_fader", "Фейдер" },
            { "defeated_hildir1", "Бренна (мини-босс Хильдир)" },
            { "defeated_hildir2", "Гейрхафа (мини-босс Хильдир)" },
            { "defeated_hildir3", "Зил и Тунвир (мини-босс Хильдир)" },
            { "defeated_brenna", "Бренна" },
            { "defeated_geirrhafa", "Гейрхафа" },
            { "defeated_zil", "Зил и Тунвир" }
        };

        private static readonly object Sync = new object();
        private static readonly object FileLock = new object();

        private static ManualLogSource _logger;
        private static string _liveFilePath = "";
        private static string _historyFilePath = "";
        private static bool _initialized;

        // Внутренние таймеры (используются только в главном потоке)
        private static DateTime _lastSecondTickUtc = DateTime.MinValue;
        private static DateTime _lastPlayerTickUtc = DateTime.MinValue;
        private static DateTime _lastWorldScanUtc = DateTime.MinValue;
        private static DateTime _lastSaveUtc = DateTime.MinValue;
        private static bool _initialWorldScanDone;
        private static ZDOMan _subscribedZdoMan;

        // Кэш классификации префабов (перестраивается при изменении ZNetScene.m_namedPrefabs)
        private static int _cachedPrefabMapSize;
        private static Dictionary<int, PrefabFlags> _prefabFlagsCache = new Dictionary<int, PrefabFlags>();
        private static HashSet<int> _tombstoneHashes = new HashSet<int>();

        // Состояние текущих суток (защищено Sync)
        private static string _localDate = "";
        private static string _startedAtLocalIso = "";
        private static string _worldName = "";
        private static string _serverName = "";
        private static int _gameDayStart;
        private static int _gameDayCurrent;
        private static bool _isDay = true;
        private static bool _isNight;
        private static string _timeOfDay = "День";
        private static int _peakOnlineCount;
        private static string _peakOnlineLocalTime = "";
        private static int _currentOnlineCount;
        private static int _maxPlayers = 10;

        private static readonly Dictionary<string, PlayerStats> PlayersByName = new Dictionary<string, PlayerStats>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ActivePlayerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool _baselineInitialized;
        private static bool _baselineBossKeysInitialized;
        private static bool _needsBaselineResync;
        private static WorldCounts _baselineCounts = new WorldCounts();
        private static WorldCounts _currentCounts = new WorldCounts();
        private static readonly HashSet<string> BaselineBossKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> CurrentBossKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> NewBossesDefeated = new List<string>();
        private static readonly List<string> NewBossKeys = new List<string>();
        private static readonly HashSet<string> NewBossKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static int _raidsCount;
        private static readonly List<string> RaidsList = new List<string>();
        private static readonly List<string> RaidKeys = new List<string>();
        private static string _lastActiveRaidKey = "";

        private static int _totalDeaths;
        private static readonly Dictionary<string, int> DeathsByPlayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> SeenTombstoneUids = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> SeenTombstoneOrder = new List<string>();

        public static void Initialize(ManualLogSource logger, string toolsRoot)
        {
            _logger = logger;
            string baseRoot = string.IsNullOrEmpty(toolsRoot) ? Directory.GetCurrentDirectory() : toolsRoot;
            string logsDir = Path.Combine(baseRoot, "logs");
            _liveFilePath = Path.Combine(logsDir, "chronicle_live.json");
            _historyFilePath = Path.Combine(logsDir, "chronicle_history.jsonl");

            DateTime nowUtc = DateTime.UtcNow;
            _lastSecondTickUtc = DateTime.MinValue;
            _lastPlayerTickUtc = DateTime.MinValue;
            _lastWorldScanUtc = DateTime.MinValue;
            _lastSaveUtc = nowUtc;
            _initialWorldScanDone = false;
            _lastActiveRaidKey = "";

            lock (Sync)
            {
                _cachedPrefabMapSize = 0;
                _prefabFlagsCache = new Dictionary<int, PrefabFlags>();
                _tombstoneHashes = new HashSet<int>();
                ActivePlayerNames.Clear();

                if (!TryLoadLiveStateLocked())
                {
                    ResetDayLocked(DateTime.Now, resetBaseline: true, preserveCurrentOnline: false);
                }

                _initialized = true;
            }
        }

        public static void Shutdown()
        {
            UnsubscribeZdoDestroyed();
            SaveLiveState();
        }

        public static void Tick()
        {
            if (!_initialized) return;

            DateTime nowUtc = DateTime.UtcNow;
            if (_lastSecondTickUtc != DateTime.MinValue && (nowUtc - _lastSecondTickUtc).TotalSeconds < SecondTickIntervalSec)
                return;

            string liveWorld = GetLiveWorldNameSafe();
            if (IsIgnoredWorld(liveWorld))
                return;

            double dtSec = 0.0;
            if (_lastPlayerTickUtc != DateTime.MinValue)
            {
                dtSec = (nowUtc - _lastPlayerTickUtc).TotalSeconds;
                if (dtSec < 0.0) dtSec = 0.0;
                if (dtSec > MaxOnlineDeltaSec) dtSec = MaxOnlineDeltaSec;
            }
            _lastSecondTickUtc = nowUtc;
            _lastPlayerTickUtc = nowUtc;

            EnsureZdoSubscribed();
            UpdatePlayersAndMetadata(dtSec, nowUtc);
            UpdateDayTimeAndRaid();

            if (IsWorldReady())
            {
                bool shouldScan = !_initialWorldScanDone ||
                                  _lastWorldScanUtc == DateTime.MinValue ||
                                  (nowUtc - _lastWorldScanUtc).TotalSeconds >= WorldScanIntervalSec;
                if (shouldScan)
                {
                    bool firstScan = !_initialWorldScanDone;
                    ScanWorldSnapshot(force: firstScan);
                    _initialWorldScanDone = true;
                    if (firstScan)
                        SaveLiveState();
                }
            }

            if ((nowUtc - _lastSaveUtc).TotalSeconds >= SaveIntervalSec)
            {
                SaveLiveState();
            }
        }

        public static Dictionary<string, object> GetTodaySnapshot()
        {
            string liveWorld = GetLiveWorldNameSafe();
            bool ignored = IsIgnoredWorld(liveWorld);
            if (!ignored && IsWorldReady())
            {
                UpdatePlayersAndMetadata(0.0, DateTime.UtcNow);
                UpdateDayTimeAndRaid();
                ScanWorldSnapshot(force: false);
            }

            if (!ignored)
            {
                SaveLiveState();
            }

            lock (Sync)
            {
                return BuildSnapshotLocked(includeInternal: false);
            }
        }

        public static Dictionary<string, object> RolloverDay()
        {
            string liveWorld = GetLiveWorldNameSafe();
            if (IsIgnoredWorld(liveWorld))
            {
                lock (Sync)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "rolloverCompleted", false },
                        { "ignoredWorld", liveWorld },
                        { "summary", BuildSnapshotLocked(includeInternal: false) },
                        { "nextLocalDate", _localDate },
                        { "nextStartedAtLocalIso", _startedAtLocalIso }
                    };
                }
            }

            bool worldReady = IsWorldReady();
            if (worldReady)
            {
                UpdatePlayersAndMetadata(0.0, DateTime.UtcNow);
                UpdateDayTimeAndRaid();
                ScanWorldSnapshot(force: true);
            }

            Dictionary<string, object> finalSnapshot;
            lock (Sync)
            {
                finalSnapshot = BuildSnapshotLocked(includeInternal: false);
            }

            AppendHistoryLine(finalSnapshot);

            string nextLocalDate;
            string nextStartedIso;
            DateTime nowLocal = DateTime.Now;
            DateTime nowUtc = DateTime.UtcNow;

            List<string> onlineNow = ReadOnlinePlayerNames();

            lock (Sync)
            {
                ResetDayLocked(nowLocal, resetBaseline: !worldReady, preserveCurrentOnline: true);

                if (worldReady)
                {
                    _baselineCounts = _currentCounts.Clone();
                    _baselineInitialized = true;
                    BaselineBossKeys.Clear();
                    foreach (string key in CurrentBossKeys)
                        BaselineBossKeys.Add(key);
                    _baselineBossKeysInitialized = true;
                }

                // Сохраняем текущих онлайн-игроков как активные сессии нового дня
                ActivePlayerNames.Clear();
                string nowUtcIso = nowUtc.ToString("o");
                for (int i = 0; i < onlineNow.Count; i++)
                {
                    string name = onlineNow[i];
                    if (string.IsNullOrEmpty(name)) continue;
                    ActivePlayerNames.Add(name);
                    PlayersByName[name] = new PlayerStats
                    {
                        Name = name,
                        TotalOnlineSeconds = 0.0,
                        SessionsCount = 1,
                        LastSeenUtc = nowUtcIso,
                        IsOnline = true
                    };
                }

                _currentOnlineCount = ActivePlayerNames.Count;
                _peakOnlineCount = _currentOnlineCount;
                _peakOnlineLocalTime = _currentOnlineCount > 0 ? nowLocal.ToString("HH:mm", CultureInfo.InvariantCulture) : "";

                // Не сбрасываем _lastActiveRaidKey, чтобы продолжающийся через полночь рейд не засчитался дважды
                nextLocalDate = _localDate;
                nextStartedIso = _startedAtLocalIso;
            }

            _lastPlayerTickUtc = nowUtc;
            SaveLiveState();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "rolloverCompleted", true },
                { "summary", finalSnapshot },
                { "nextLocalDate", nextLocalDate },
                { "nextStartedAtLocalIso", nextStartedIso }
            };
        }

        public static void SaveLiveState()
        {
            if (!_initialized || string.IsNullOrEmpty(_liveFilePath)) return;

            string liveWorld = GetLiveWorldNameSafe();
            if (IsIgnoredWorld(liveWorld)) return;

            Dictionary<string, object> snapshot;
            lock (Sync)
            {
                if (IsIgnoredWorld(_worldName)) return;
                snapshot = BuildSnapshotLocked(includeInternal: true);
            }

            _lastSaveUtc = DateTime.UtcNow;

            try
            {
                string json = MiniJson.Serialize(snapshot);
                AtomicWriteText(_liveFilePath, json);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Не удалось сохранить chronicle_live.json: " + ex.Message);
            }
        }

        private static bool IsIgnoredWorld(string worldName)
        {
            return !string.IsNullOrEmpty(worldName) &&
                   string.Equals(worldName.Trim(), "TestWorld", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetLiveWorldNameSafe()
        {
            var znet = ZNet.instance;
            if (znet == null) return "";
            try { return (znet.GetWorldName() ?? "").Trim(); }
            catch { return ""; }
        }

        private static bool IsWorldReady()
        {
            var znet = ZNet.instance;
            return znet != null &&
                   !znet.HaveStopped &&
                   ZDOMan.instance != null &&
                   ZNetScene.instance != null &&
                   EnvMan.instance != null;
        }

        private static void EnsureZdoSubscribed()
        {
            var current = ZDOMan.instance;
            if (ReferenceEquals(current, _subscribedZdoMan)) return;

            UnsubscribeZdoDestroyed();

            if (current != null)
            {
                try
                {
                    current.m_onZDODestroyed += OnZdoDestroyed;
                    _subscribedZdoMan = current;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Не удалось подписаться на ZDOMan.m_onZDODestroyed: " + ex.Message);
                }
            }
        }

        private static void UnsubscribeZdoDestroyed()
        {
            var sub = _subscribedZdoMan;
            _subscribedZdoMan = null;
            if (sub == null) return;
            try
            {
                sub.m_onZDODestroyed -= OnZdoDestroyed;
            }
            catch { }
        }

        private static void OnZdoDestroyed(ZDO zdo)
        {
            if (zdo == null || IsIgnoredWorld(GetLiveWorldNameSafe())) return;

            int prefabHash;
            try { prefabHash = zdo.GetPrefab(); }
            catch { return; }

            bool isTombstone;
            lock (Sync)
            {
                isTombstone = _tombstoneHashes.Contains(prefabHash);
            }
            if (!isTombstone) return;

            string uidStr = zdo.m_uid.ToString();
            string ownerName = "";
            try { ownerName = zdo.GetString(ZDOVars.s_ownerName, ""); }
            catch { }

            lock (Sync)
            {
                if (!_baselineInitialized)
                {
                    RememberTombstoneLocked(uidStr);
                    return;
                }

                if (RememberTombstoneLocked(uidStr))
                {
                    RecordDeathLocked(ownerName);
                }
            }
        }

        private static List<string> ReadOnlinePlayerNames()
        {
            var result = new List<string>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var znet = ZNet.instance;
            if (znet == null) return result;

            List<ZNetPeer> peers = null;
            try { peers = znet.GetConnectedPeers(); }
            catch { peers = null; }

            if (peers == null) return result;

            for (int i = 0; i < peers.Count; i++)
            {
                var p = peers[i];
                if (p == null) continue;
                string name = (p.m_playerName ?? "").Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (unique.Add(name))
                    result.Add(name);
            }
            return result;
        }

        private static void UpdatePlayersAndMetadata(double dtSec, DateTime nowUtc)
        {
            var znet = ZNet.instance;
            string worldName = "";
            string serverName = BridgeActions.GetServerNameSafe();
            int maxPlayers = ZNet.ServerPlayerLimit > 0 ? ZNet.ServerPlayerLimit : 10;

            if (znet != null)
            {
                try { worldName = znet.GetWorldName() ?? ""; } catch { }
            }

            List<string> onlineNow = ReadOnlinePlayerNames();
            var onlineSet = new HashSet<string>(onlineNow, StringComparer.OrdinalIgnoreCase);
            string nowUtcIso = nowUtc.ToString("o");
            string nowLocalHhMm = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

            lock (Sync)
            {
                if (!string.IsNullOrEmpty(worldName) && !IsIgnoredWorld(worldName))
                {
                    bool worldChanged = string.IsNullOrEmpty(_worldName) ||
                                        !string.Equals(_worldName, worldName, StringComparison.OrdinalIgnoreCase);
                    if (_needsBaselineResync || worldChanged)
                    {
                        string todayLocal = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        bool sameLocalDate = string.Equals(_localDate, todayLocal, StringComparison.Ordinal);

                        if (!sameLocalDate)
                        {
                            _localDate = todayLocal;
                            _startedAtLocalIso = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                            PlayersByName.Clear();
                            ActivePlayerNames.Clear();
                            _currentOnlineCount = 0;
                            _peakOnlineCount = 0;
                            _peakOnlineLocalTime = "";
                            _raidsCount = 0;
                            RaidsList.Clear();
                            RaidKeys.Clear();
                        }

                        // Переснимаем чистую базовую точку нового/исправленного мира без ложных построек и старых могил
                        string prevWorld = _worldName;
                        _worldName = worldName;
                        _gameDayStart = 0;
                        _baselineInitialized = false;
                        _baselineBossKeysInitialized = false;
                        _baselineCounts = new WorldCounts();
                        _currentCounts = new WorldCounts();
                        BaselineBossKeys.Clear();
                        NewBossesDefeated.Clear();
                        NewBossKeys.Clear();
                        NewBossKeySet.Clear();
                        _totalDeaths = 0;
                        DeathsByPlayer.Clear();
                        SeenTombstoneUids.Clear();
                        SeenTombstoneOrder.Clear();
                        _initialWorldScanDone = false;
                        _needsBaselineResync = true;

                        _logger?.LogInfo("[ValheimPanelBridge] [CHRONICLE] Запланирован чистый baseline для мира '" +
                                         worldName + "' (предыдущий: '" + prevWorld + "', сохранить онлайн дня: " +
                                         (sameLocalDate ? "да" : "нет") + ").");
                    }
                }
                if (!string.IsNullOrEmpty(serverName)) _serverName = serverName;
                _maxPlayers = maxPlayers;

                // Отмечаем оффлайн у всех игроков, затем актуализируем онлайн
                foreach (var kv in PlayersByName)
                {
                    kv.Value.IsOnline = false;
                }

                for (int i = 0; i < onlineNow.Count; i++)
                {
                    string name = onlineNow[i];
                    if (!PlayersByName.TryGetValue(name, out PlayerStats stats))
                    {
                        stats = new PlayerStats
                        {
                            Name = name,
                            TotalOnlineSeconds = 0.0,
                            SessionsCount = 0,
                            LastSeenUtc = nowUtcIso,
                            IsOnline = true
                        };
                        PlayersByName[name] = stats;
                    }

                    bool wasOnline = ActivePlayerNames.Contains(name);
                    if (!wasOnline)
                    {
                        stats.SessionsCount++;
                    }
                    else if (dtSec > 0.0)
                    {
                        stats.TotalOnlineSeconds += dtSec;
                    }

                    stats.IsOnline = true;
                    stats.LastSeenUtc = nowUtcIso;
                }

                ActivePlayerNames.Clear();
                foreach (string name in onlineSet)
                    ActivePlayerNames.Add(name);

                _currentOnlineCount = onlineSet.Count;
                if (_currentOnlineCount > _peakOnlineCount)
                {
                    _peakOnlineCount = _currentOnlineCount;
                    _peakOnlineLocalTime = nowLocalHhMm;
                }
            }
        }

        private static void UpdateDayTimeAndRaid()
        {
            var env = EnvMan.instance;
            var znet = ZNet.instance;
            if (env != null && znet != null)
            {
                try
                {
                    int day = env.GetDay();
                    bool isDay = EnvMan.IsDay();
                    bool isNight = EnvMan.IsNight();
                    string timeOfDay = isNight && !isDay ? "Ночь" : "День";

                    lock (Sync)
                    {
                        _gameDayCurrent = day;
                        if ((_gameDayStart <= 0 || !_baselineInitialized) && day > 0)
                            _gameDayStart = day;
                        _isDay = isDay;
                        _isNight = isNight;
                        _timeOfDay = timeOfDay;
                    }
                }
                catch { }
            }

            var randEv = RandEventSystem.instance;
            if (randEv != null)
            {
                string rawRaid = "";
                try
                {
                    var ev = randEv.GetCurrentRandomEvent();
                    if (ev != null) rawRaid = (ev.m_name ?? "").Trim();
                }
                catch { rawRaid = ""; }

                if (string.IsNullOrEmpty(rawRaid))
                {
                    _lastActiveRaidKey = "";
                }
                else if (!string.Equals(rawRaid, _lastActiveRaidKey, StringComparison.OrdinalIgnoreCase))
                {
                    _lastActiveRaidKey = rawRaid;
                    string label = TranslateRaidName(rawRaid);
                    lock (Sync)
                    {
                        _raidsCount++;
                        RaidKeys.Add(rawRaid);
                        RaidsList.Add(label);
                    }
                }
            }
        }

        private static void ScanWorldSnapshot(bool force)
        {
            if (IsIgnoredWorld(GetLiveWorldNameSafe()))
                return;

            DateTime nowUtc = DateTime.UtcNow;
            if (!force && _lastWorldScanUtc != DateTime.MinValue &&
                (nowUtc - _lastWorldScanUtc).TotalSeconds < WorldScanMinThrottleSec)
            {
                return;
            }

            var zdoMan = ZDOMan.instance;
            var scene = ZNetScene.instance;
            if (zdoMan == null || scene == null || FieldObjectsById == null || FieldNamedPrefabs == null)
                return;

            Dictionary<int, GameObject> namedPrefabs;
            Dictionary<ZDOID, ZDO> objectsById;
            try
            {
                namedPrefabs = FieldNamedPrefabs.GetValue(scene) as Dictionary<int, GameObject>;
                objectsById = FieldObjectsById.GetValue(zdoMan) as Dictionary<ZDOID, ZDO>;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Ошибка чтения словарей ZDOMan/ZNetScene: " + ex.Message);
                return;
            }

            if (namedPrefabs == null || objectsById == null) return;

            _lastWorldScanUtc = nowUtc;

            Dictionary<int, PrefabFlags> flagsMap = EnsurePrefabFlagsCache(namedPrefabs);
            var counts = new WorldCounts();
            var foundTombstones = new List<KeyValuePair<string, string>>();

            try
            {
                foreach (var zdo in objectsById.Values)
                {
                    if (zdo == null) continue;
                    counts.TotalObjects++;

                    int prefabHash = zdo.GetPrefab();
                    if (!flagsMap.TryGetValue(prefabHash, out PrefabFlags flags) || flags == PrefabFlags.None)
                        continue;

                    // Считаем постройки, сундуки и порталы строго созданные игроками (ZDOVars.s_creator != 0)
                    bool hasPlayerPieceFlags = (flags & (PrefabFlags.Piece | PrefabFlags.Container | PrefabFlags.Portal)) != 0;
                    if (hasPlayerPieceFlags)
                    {
                        bool isPlayerCreated = false;
                        try { isPlayerCreated = zdo.GetLong(ZDOVars.s_creator, 0L) != 0L; }
                        catch { isPlayerCreated = false; }

                        if (isPlayerCreated)
                        {
                            if ((flags & PrefabFlags.Piece) != 0) counts.BuiltPieces++;
                            if ((flags & PrefabFlags.Container) != 0) counts.Containers++;
                            if ((flags & PrefabFlags.Portal) != 0) counts.Portals++;
                        }
                    }

                    if ((flags & PrefabFlags.Ship) != 0) counts.Ships++;
                    if ((flags & PrefabFlags.Plant) != 0) counts.Plants++;

                    if ((flags & PrefabFlags.TombStone) != 0)
                    {
                        string uidStr = zdo.m_uid.ToString();
                        string ownerName = "";
                        try { ownerName = zdo.GetString(ZDOVars.s_ownerName, ""); }
                        catch { }
                        foundTombstones.Add(new KeyValuePair<string, string>(uidStr, ownerName));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Ошибка обхода ZDOMan.m_objectsByID: " + ex.Message);
                return;
            }

            var defeatedKeys = ReadDefeatedBossKeys();

            lock (Sync)
            {
                _currentCounts = counts;

                // Если базовая точка суток ещё не зафиксирована, просто запоминаем существующие надгробия без начисления смертей
                if (!_baselineInitialized)
                {
                    for (int i = 0; i < foundTombstones.Count; i++)
                        RememberTombstoneLocked(foundTombstones[i].Key);
                }
                else
                {
                    for (int i = 0; i < foundTombstones.Count; i++)
                    {
                        if (RememberTombstoneLocked(foundTombstones[i].Key))
                            RecordDeathLocked(foundTombstones[i].Value);
                    }
                }

                CurrentBossKeys.Clear();
                for (int i = 0; i < defeatedKeys.Count; i++)
                    CurrentBossKeys.Add(defeatedKeys[i]);

                if (!_baselineInitialized || !_baselineBossKeysInitialized)
                {
                    BaselineBossKeys.Clear();
                    for (int i = 0; i < defeatedKeys.Count; i++)
                        BaselineBossKeys.Add(defeatedKeys[i]);
                    _baselineBossKeysInitialized = true;
                }
                else
                {
                    for (int i = 0; i < defeatedKeys.Count; i++)
                    {
                        string key = defeatedKeys[i];
                        if (!BaselineBossKeys.Contains(key) && NewBossKeySet.Add(key))
                        {
                            NewBossKeys.Add(key);
                            NewBossesDefeated.Add(TranslateBossName(key));
                        }
                    }
                }

                if (!_baselineInitialized)
                {
                    _baselineCounts = counts.Clone();
                    _baselineInitialized = true;
                    _needsBaselineResync = false;
                    if (_gameDayCurrent > 0 && _gameDayStart <= 0)
                        _gameDayStart = _gameDayCurrent;
                }
            }
        }

        private static Dictionary<int, PrefabFlags> EnsurePrefabFlagsCache(Dictionary<int, GameObject> namedPrefabs)
        {
            lock (Sync)
            {
                if (_prefabFlagsCache.Count > 0 && namedPrefabs.Count == _cachedPrefabMapSize)
                    return _prefabFlagsCache;
            }

            var newCache = new Dictionary<int, PrefabFlags>(namedPrefabs.Count);
            var newTombstones = new HashSet<int>();

            foreach (var kv in namedPrefabs)
            {
                var go = kv.Value;
                if (go == null) continue;

                string goName = "";
                try { goName = go.name ?? ""; } catch { }

                bool isTombStone = go.GetComponent<TombStone>() != null ||
                                   string.Equals(goName, "Player_tombstone", StringComparison.OrdinalIgnoreCase);
                bool isShip = go.GetComponent<Ship>() != null;
                bool isPlant = go.GetComponent<Plant>() != null;
                bool isPortal = go.GetComponent<TeleportWorld>() != null;
                bool isPiece = !isTombStone && !isShip &&
                               (go.GetComponent<Piece>() != null || go.GetComponent<WearNTear>() != null);
                bool isContainer = !isTombStone && go.GetComponent<Container>() != null &&
                                   (isPiece ||
                                    goName.IndexOf("chest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    goName.IndexOf("barrel", StringComparison.OrdinalIgnoreCase) >= 0);

                PrefabFlags flags = PrefabFlags.None;
                if (isPiece) flags |= PrefabFlags.Piece;
                if (isContainer) flags |= PrefabFlags.Container;
                if (isPortal) flags |= PrefabFlags.Portal;
                if (isShip) flags |= PrefabFlags.Ship;
                if (isPlant) flags |= PrefabFlags.Plant;
                if (isTombStone)
                {
                    flags |= PrefabFlags.TombStone;
                    newTombstones.Add(kv.Key);
                }

                if (flags != PrefabFlags.None)
                    newCache[kv.Key] = flags;
            }

            lock (Sync)
            {
                _prefabFlagsCache = newCache;
                _tombstoneHashes = newTombstones;
                _cachedPrefabMapSize = namedPrefabs.Count;
                return _prefabFlagsCache;
            }
        }

        private static List<string> ReadDefeatedBossKeys()
        {
            var result = new List<string>();
            var zoneSys = ZoneSystem.instance;
            if (zoneSys == null) return result;

            List<string> globalKeys = null;
            try { globalKeys = zoneSys.GetGlobalKeys(); }
            catch { globalKeys = null; }

            if (globalKeys == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < globalKeys.Count; i++)
            {
                string key = (globalKeys[i] ?? "").Trim();
                if (key.StartsWith("defeated_", StringComparison.OrdinalIgnoreCase) && seen.Add(key))
                    result.Add(key.ToLowerInvariant());
            }
            return result;
        }

        private static bool RememberTombstoneLocked(string uidStr)
        {
            if (string.IsNullOrEmpty(uidStr)) return false;
            if (!SeenTombstoneUids.Add(uidStr)) return false;

            SeenTombstoneOrder.Add(uidStr);
            if (SeenTombstoneOrder.Count > MaxSeenTombstoneUids)
            {
                int excess = SeenTombstoneOrder.Count - MaxSeenTombstoneUids;
                for (int i = 0; i < excess; i++)
                    SeenTombstoneUids.Remove(SeenTombstoneOrder[i]);
                SeenTombstoneOrder.RemoveRange(0, excess);
            }
            return true;
        }

        private static void RecordDeathLocked(string ownerName)
        {
            string cleanOwner = (ownerName ?? "").Trim();
            if (string.IsNullOrEmpty(cleanOwner))
                cleanOwner = "Викинг";

            _totalDeaths++;
            if (DeathsByPlayer.TryGetValue(cleanOwner, out int count))
                DeathsByPlayer[cleanOwner] = count + 1;
            else
                DeathsByPlayer[cleanOwner] = 1;
        }

        private static void ResetDayLocked(DateTime nowLocal, bool resetBaseline, bool preserveCurrentOnline)
        {
            _localDate = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _startedAtLocalIso = nowLocal.ToString("o", CultureInfo.InvariantCulture);
            _gameDayStart = _gameDayCurrent;

            PlayersByName.Clear();
            if (!preserveCurrentOnline)
            {
                ActivePlayerNames.Clear();
                _currentOnlineCount = 0;
            }
            _peakOnlineCount = _currentOnlineCount;
            _peakOnlineLocalTime = _currentOnlineCount > 0 ? nowLocal.ToString("HH:mm", CultureInfo.InvariantCulture) : "";

            if (resetBaseline)
            {
                _baselineInitialized = false;
                _baselineBossKeysInitialized = false;
                _needsBaselineResync = true;
                _baselineCounts = new WorldCounts();
                BaselineBossKeys.Clear();
            }

            NewBossesDefeated.Clear();
            NewBossKeys.Clear();
            NewBossKeySet.Clear();

            _raidsCount = 0;
            RaidsList.Clear();
            RaidKeys.Clear();

            _totalDeaths = 0;
            DeathsByPlayer.Clear();
        }

        private static Dictionary<string, object> BuildSnapshotLocked(bool includeInternal)
        {
            var playersList = new List<Dictionary<string, object>>(PlayersByName.Count);
            foreach (var p in PlayersByName.Values)
            {
                playersList.Add(new Dictionary<string, object>
                {
                    { "name", p.Name },
                    { "totalOnlineSeconds", (long)Math.Round(p.TotalOnlineSeconds) },
                    { "sessionsCount", p.SessionsCount },
                    { "lastSeenUtc", p.LastSeenUtc },
                    { "isOnline", p.IsOnline }
                });
            }
            playersList.Sort((a, b) =>
            {
                long sa = Convert.ToInt64(a["totalOnlineSeconds"], CultureInfo.InvariantCulture);
                long sb = Convert.ToInt64(b["totalOnlineSeconds"], CultureInfo.InvariantCulture);
                int cmp = sb.CompareTo(sa);
                if (cmp != 0) return cmp;
                return string.Compare(Convert.ToString(a["name"]), Convert.ToString(b["name"]), StringComparison.OrdinalIgnoreCase);
            });

            var deathsDict = new Dictionary<string, object>(DeathsByPlayer.Count);
            foreach (var kv in DeathsByPlayer)
                deathsDict[kv.Key] = kv.Value;

            var deltas = new Dictionary<string, object>
            {
                { "builtPiecesDelta", _currentCounts.BuiltPieces - _baselineCounts.BuiltPieces },
                { "containersDelta", _currentCounts.Containers - _baselineCounts.Containers },
                { "portalsDelta", _currentCounts.Portals - _baselineCounts.Portals },
                { "shipsDelta", _currentCounts.Ships - _baselineCounts.Ships },
                { "plantsDelta", _currentCounts.Plants - _baselineCounts.Plants },
                { "totalObjectsDelta", _currentCounts.TotalObjects - _baselineCounts.TotalObjects }
            };

            int gameDaysPassed = Math.Max(0, _gameDayCurrent - _gameDayStart);

            var dict = new Dictionary<string, object>
            {
                { "ok", true },
                { "bridgeVersion", Plugin.PluginVersion },
                { "localDate", _localDate },
                { "startedAtLocalIso", _startedAtLocalIso },
                { "updatedAtUtc", DateTime.UtcNow.ToString("o") },
                { "worldName", _worldName },
                { "serverName", _serverName },
                { "gameDayStart", _gameDayStart },
                { "gameDayCurrent", _gameDayCurrent },
                { "gameDaysPassed", gameDaysPassed },
                { "isDay", _isDay },
                { "isNight", _isNight },
                { "timeOfDay", _timeOfDay },
                { "peakOnlineCount", _peakOnlineCount },
                { "peakOnlineLocalTime", _peakOnlineLocalTime },
                { "currentOnlineCount", _currentOnlineCount },
                { "maxPlayers", _maxPlayers },
                { "players", playersList },
                { "worldCounts", _currentCounts.ToDict() },
                { "baselineCounts", _baselineCounts.ToDict() },
                { "deltas", deltas },
                { "raidsCount", _raidsCount },
                { "raidsList", new List<string>(RaidsList) },
                { "raidKeys", new List<string>(RaidKeys) },
                { "totalDeaths", _totalDeaths },
                { "deathsByPlayer", deathsDict },
                { "newBossesDefeated", new List<string>(NewBossesDefeated) },
                { "newBossKeys", new List<string>(NewBossKeys) }
            };

            if (includeInternal)
            {
                dict["baselineInitialized"] = _baselineInitialized;
                dict["baselineBossKeysInitialized"] = _baselineBossKeysInitialized;
                dict["needsBaselineResync"] = _needsBaselineResync;
                dict["baselineBossKeys"] = new List<string>(BaselineBossKeys);
                dict["seenTombstoneUids"] = new List<string>(SeenTombstoneOrder);
            }

            return dict;
        }

        private static bool TryLoadLiveStateLocked()
        {
            if (string.IsNullOrEmpty(_liveFilePath) || !File.Exists(_liveFilePath))
                return false;

            try
            {
                string json = File.ReadAllText(_liveFilePath, Encoding.UTF8);
                var root = PrefabGuardService.SimpleJsonReader.Parse(json) as Dictionary<string, object>;
                if (root == null) return false;

                string localDate = GetString(root, "localDate");
                if (string.IsNullOrEmpty(localDate)) return false;

                _localDate = localDate;
                _startedAtLocalIso = GetString(root, "startedAtLocalIso");
                if (string.IsNullOrEmpty(_startedAtLocalIso))
                    _startedAtLocalIso = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);

                _worldName = GetString(root, "worldName");
                _serverName = GetString(root, "serverName");
                _gameDayStart = GetInt(root, "gameDayStart");
                _gameDayCurrent = GetInt(root, "gameDayCurrent");
                _isDay = GetBool(root, "isDay", true);
                _isNight = GetBool(root, "isNight", false);
                _timeOfDay = GetString(root, "timeOfDay");
                if (string.IsNullOrEmpty(_timeOfDay))
                    _timeOfDay = _isNight && !_isDay ? "Ночь" : "День";

                _peakOnlineCount = GetInt(root, "peakOnlineCount");
                _peakOnlineLocalTime = GetString(root, "peakOnlineLocalTime");
                _maxPlayers = GetInt(root, "maxPlayers");
                if (_maxPlayers <= 0) _maxPlayers = 10;
                _currentOnlineCount = 0;

                PlayersByName.Clear();
                var playersRaw = GetList(root, "players");
                if (playersRaw != null)
                {
                    for (int i = 0; i < playersRaw.Count; i++)
                    {
                        var pd = playersRaw[i] as Dictionary<string, object>;
                        if (pd == null) continue;
                        string name = GetString(pd, "name").Trim();
                        if (string.IsNullOrEmpty(name)) continue;

                        PlayersByName[name] = new PlayerStats
                        {
                            Name = name,
                            TotalOnlineSeconds = Math.Max(0.0, GetDouble(pd, "totalOnlineSeconds")),
                            SessionsCount = Math.Max(0, GetInt(pd, "sessionsCount")),
                            LastSeenUtc = GetString(pd, "lastSeenUtc"),
                            IsOnline = false
                        };
                    }
                }

                _baselineCounts = ReadWorldCounts(root, "baselineCounts");
                _currentCounts = ReadWorldCounts(root, "worldCounts");
                _needsBaselineResync = GetBool(root, "needsBaselineResync", false);
                if (string.IsNullOrEmpty(_worldName) || IsIgnoredWorld(_worldName))
                {
                    _needsBaselineResync = true;
                }
                _baselineInitialized = !_needsBaselineResync && (GetBool(root, "baselineInitialized", false) || _baselineCounts.TotalObjects > 0);

                BaselineBossKeys.Clear();
                var baseBossesRaw = GetList(root, "baselineBossKeys");
                if (baseBossesRaw != null)
                {
                    for (int i = 0; i < baseBossesRaw.Count; i++)
                    {
                        string k = (Convert.ToString(baseBossesRaw[i], CultureInfo.InvariantCulture) ?? "").Trim();
                        if (!string.IsNullOrEmpty(k))
                            BaselineBossKeys.Add(k.ToLowerInvariant());
                    }
                    _baselineBossKeysInitialized = GetBool(root, "baselineBossKeysInitialized", true);
                }
                else
                {
                    _baselineBossKeysInitialized = GetBool(root, "baselineBossKeysInitialized", false);
                }

                NewBossesDefeated.Clear();
                ReadStringListInto(root, "newBossesDefeated", NewBossesDefeated);

                NewBossKeys.Clear();
                NewBossKeySet.Clear();
                ReadStringListInto(root, "newBossKeys", NewBossKeys);
                for (int i = 0; i < NewBossKeys.Count; i++)
                    NewBossKeySet.Add(NewBossKeys[i]);

                _raidsCount = Math.Max(0, GetInt(root, "raidsCount"));
                RaidsList.Clear();
                ReadStringListInto(root, "raidsList", RaidsList);
                RaidKeys.Clear();
                ReadStringListInto(root, "raidKeys", RaidKeys);

                _totalDeaths = Math.Max(0, GetInt(root, "totalDeaths"));
                DeathsByPlayer.Clear();
                if (root.TryGetValue("deathsByPlayer", out object deathsObj) && deathsObj is Dictionary<string, object> deathsDict)
                {
                    foreach (var kv in deathsDict)
                    {
                        string key = (kv.Key ?? "").Trim();
                        if (string.IsNullOrEmpty(key)) continue;
                        int val = ToInt(kv.Value);
                        if (val > 0) DeathsByPlayer[key] = val;
                    }
                }

                SeenTombstoneUids.Clear();
                SeenTombstoneOrder.Clear();
                var seenRaw = GetList(root, "seenTombstoneUids");
                if (seenRaw != null)
                {
                    for (int i = 0; i < seenRaw.Count; i++)
                    {
                        string uid = (Convert.ToString(seenRaw[i], CultureInfo.InvariantCulture) ?? "").Trim();
                        if (!string.IsNullOrEmpty(uid))
                            RememberTombstoneLocked(uid);
                    }
                }

                _logger?.LogInfo("[ValheimPanelBridge] [CHRONICLE] Загружено состояние суток " + _localDate +
                                 " (база: " + (_baselineInitialized ? "да" : "нет") +
                                 ", пик: " + _peakOnlineCount +
                                 ", смертей: " + _totalDeaths +
                                 ", рейдов: " + _raidsCount + ").");
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Повреждён chronicle_live.json, запускаются новые сутки: " + ex.Message);
                return false;
            }
        }

        private static void AppendHistoryLine(Dictionary<string, object> summary)
        {
            if (string.IsNullOrEmpty(_historyFilePath) || summary == null) return;
            if (summary.TryGetValue("worldName", out object wnObj) && IsIgnoredWorld(Convert.ToString(wnObj, CultureInfo.InvariantCulture)))
                return;

            try
            {
                string line = MiniJson.Serialize(summary);
                lock (FileLock)
                {
                    var lines = new List<string>();
                    if (File.Exists(_historyFilePath))
                    {
                        string[] existing = File.ReadAllLines(_historyFilePath, Encoding.UTF8);
                        for (int i = 0; i < existing.Length; i++)
                        {
                            string s = (existing[i] ?? "").Trim();
                            if (!string.IsNullOrEmpty(s))
                                lines.Add(s);
                        }
                    }

                    lines.Add(line);
                    if (lines.Count > MaxHistoryLines)
                    {
                        int drop = lines.Count - MaxHistoryLines;
                        lines.RemoveRange(0, drop);
                    }

                    AtomicWriteText(_historyFilePath, string.Join(Environment.NewLine, lines.ToArray()) + Environment.NewLine);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [CHRONICLE] Не удалось записать chronicle_history.jsonl: " + ex.Message);
            }
        }

        private static void AtomicWriteText(string targetPath, string content)
        {
            lock (FileLock)
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tmpPath = targetPath + ".tmp";
                File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
                File.Copy(tmpPath, targetPath, true);
                try { File.Delete(tmpPath); } catch { }
            }
        }

        private static string TranslateRaidName(string rawKey)
        {
            if (RaidNamesRu.TryGetValue(rawKey, out string label))
                return label;
            return "Рейд: " + rawKey;
        }

        private static string TranslateBossName(string rawKey)
        {
            if (BossNamesRu.TryGetValue(rawKey, out string label))
                return label;

            string cleaned = rawKey;
            if (cleaned.StartsWith("defeated_", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned.Substring("defeated_".Length);
            return cleaned.Replace('_', ' ');
        }

        private static WorldCounts ReadWorldCounts(Dictionary<string, object> root, string key)
        {
            var wc = new WorldCounts();
            if (root == null || !root.TryGetValue(key, out object obj)) return wc;
            var d = obj as Dictionary<string, object>;
            if (d == null) return wc;

            wc.BuiltPieces = GetInt(d, "builtPieces");
            wc.Containers = GetInt(d, "containers");
            wc.Portals = GetInt(d, "portals");
            wc.Ships = GetInt(d, "ships");
            wc.Plants = GetInt(d, "plants");
            wc.TotalObjects = GetInt(d, "totalObjects");
            return wc;
        }

        private static void ReadStringListInto(Dictionary<string, object> root, string key, List<string> target)
        {
            var list = GetList(root, key);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                string item = Convert.ToString(list[i], CultureInfo.InvariantCulture) ?? "";
                if (!string.IsNullOrEmpty(item))
                    target.Add(item);
            }
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null) return "";
            return Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
        }

        private static int GetInt(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null) return 0;
            return ToInt(val);
        }

        private static int ToInt(object val)
        {
            if (val == null) return 0;
            try { return Convert.ToInt32(val, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static double GetDouble(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null) return 0.0;
            try { return Convert.ToDouble(val, CultureInfo.InvariantCulture); }
            catch { return 0.0; }
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool fallback)
        {
            if (dict == null || !dict.TryGetValue(key, out object val) || val == null) return fallback;
            if (val is bool b) return b;
            if (bool.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out bool parsed)) return parsed;
            return fallback;
        }

        private static List<object> GetList(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out object val)) return null;
            return val as List<object>;
        }
    }
}
