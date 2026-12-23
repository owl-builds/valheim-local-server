using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Аварийный спас-снимок (Save-on-Risk) и журнал карточек инцидентов при внезапном дисконнекте игроков.
    /// </summary>
    internal static class RescueSaveService
    {
        private const int MaxStoredCards = 50;
        private const double RiskySaveAgeSeconds = 300.0;
        private const double MinSaveAgeForEmergencySeconds = 180.0;
        private const double EmergencyCooldownSeconds = 300.0;
        private const float CacheRefreshIntervalSeconds = 2.0f;

        private sealed class CachedPlayerState
        {
            public long PeerUid;
            public string PlayerName;
            public string Endpoint;
            public Vector3 Position;
            public bool HasValidPosition;
            public DateTime UpdatedUtc;
        }

        private static readonly object CacheLock = new object();
        private static readonly object CardsLock = new object();
        private static readonly Dictionary<long, CachedPlayerState> PlayerCache = new Dictionary<long, CachedPlayerState>();
        private static readonly List<Dictionary<string, object>> Cards = new List<Dictionary<string, object>>();

        private static ManualLogSource _logger;
        private static string _cardsFilePath = "";
        private static float _nextCacheRefreshTime;
        private static volatile bool _isShuttingDown;
        private static volatile bool _pendingEmergencySave;
        private static DateTime _lastWorldSaveUtc = DateTime.MinValue;
        private static DateTime _lastEmergencySaveUtc = DateTime.MinValue;
        private static bool _worldSaveEventSubscribed;

        public static int CardsCount
        {
            get
            {
                lock (CardsLock) { return Cards.Count; }
            }
        }

        public static void Initialize(ManualLogSource logger, string toolsRoot)
        {
            _logger = logger;
            _isShuttingDown = false;
            _pendingEmergencySave = false;
            _lastWorldSaveUtc = DateTime.UtcNow;
            _lastEmergencySaveUtc = DateTime.MinValue;

            string baseRoot = string.IsNullOrEmpty(toolsRoot) ? Directory.GetCurrentDirectory() : toolsRoot;
            _cardsFilePath = Path.Combine(baseRoot, "logs", "rescue_cards.jsonl");

            LoadExistingCards();

            if (!_worldSaveEventSubscribed)
            {
                ZNet.WorldSaveFinished += OnWorldSaveFinished;
                _worldSaveEventSubscribed = true;
            }
        }

        public static void Shutdown()
        {
            if (_worldSaveEventSubscribed)
            {
                ZNet.WorldSaveFinished -= OnWorldSaveFinished;
                _worldSaveEventSubscribed = false;
            }
            lock (CacheLock) { PlayerCache.Clear(); }
        }

        public static void NotifyWorldSaved()
        {
            _lastWorldSaveUtc = DateTime.UtcNow;
        }

        public static void MarkShuttingDown()
        {
            _isShuttingDown = true;
            _pendingEmergencySave = false;
        }

        private static void OnWorldSaveFinished()
        {
            _lastWorldSaveUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// Вызывается из Plugin.Update() в главном потоке Unity.
        /// Обновляет кэш позиций раз в 2 секунды и выполняет отложенный спас-сейв на следующем кадре.
        /// </summary>
        public static void Tick()
        {
            var znet = ZNet.instance;
            if (znet != null && !znet.HaveStopped && _isShuttingDown)
            {
                // Новый экземпляр мира поднялся после остановки предыдущего.
                _isShuttingDown = false;
                _lastWorldSaveUtc = DateTime.UtcNow;
            }

            if (_pendingEmergencySave)
            {
                _pendingEmergencySave = false;
                TryExecuteEmergencySave();
            }

            float now = Time.unscaledTime;
            if (now < _nextCacheRefreshTime) return;
            _nextCacheRefreshTime = now + CacheRefreshIntervalSeconds;

            RefreshPlayerPositionCache();
        }

        private static void TryExecuteEmergencySave()
        {
            var znet = ZNet.instance;
            if (znet == null || znet.HaveStopped || _isShuttingDown) return;
            if (znet.GetWorld() == null) return;
            if (PrefabGuardService.GuardTripped) return;

            try
            {
                // В Valheim 1.0.32 сигнатура: ZNet.Save(Boolean sync, Boolean saveOtherPlayerProfiles, Boolean waitForNextFrame).
                znet.Save(false, true, false);
                _lastWorldSaveUtc = DateTime.UtcNow;
                _logger?.LogInfo("[ValheimPanelBridge] [RESCUE SAVE] Внеочередное сохранение мира запущено (неблокирующее).");
            }
            catch (Exception ex)
            {
                _logger?.LogError("[ValheimPanelBridge] [RESCUE SAVE] Ошибка запуска внеочередного сохранения: " + ex.Message);
            }
        }

        private static void RefreshPlayerPositionCache()
        {
            var znet = ZNet.instance;
            var zdoman = ZDOMan.instance;
            if (znet == null || zdoman == null || znet.HaveStopped) return;

            List<ZNetPeer> peers = null;
            try { peers = znet.GetPeers(); } catch { peers = null; }
            if (peers == null) return;

            var activeUids = new HashSet<long>();
            DateTime utcNow = DateTime.UtcNow;

            lock (CacheLock)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (peer == null) continue;
                    activeUids.Add(peer.m_uid);

                    if (peer.m_characterID.IsNone()) continue;
                    ZDO zdo = null;
                    try { zdo = zdoman.GetZDO(peer.m_characterID); } catch { zdo = null; }
                    if (zdo == null) continue;

                    Vector3 pos;
                    try { pos = zdo.GetPosition(); } catch { continue; }
                    if (!IsValidPosition(pos)) continue;

                    string endpoint = "";
                    if (peer.m_socket != null)
                    {
                        try { endpoint = peer.m_socket.GetEndPointString() ?? ""; } catch { }
                    }

                    PlayerCache[peer.m_uid] = new CachedPlayerState
                    {
                        PeerUid = peer.m_uid,
                        PlayerName = peer.m_playerName ?? "",
                        Endpoint = endpoint,
                        Position = pos,
                        HasValidPosition = true,
                        UpdatedUtc = utcNow
                    };
                }

                // Удаляем устаревшие записи для уже отсутствующих пиров.
                if (PlayerCache.Count > activeUids.Count)
                {
                    var toRemove = new List<long>();
                    foreach (var kv in PlayerCache)
                    {
                        if (!activeUids.Contains(kv.Key))
                            toRemove.Add(kv.Key);
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                        PlayerCache.Remove(toRemove[i]);
                }
            }
        }

        public static void OnPeerDisconnected(ZNetPeer peer)
        {
            if (peer == null) return;
            var znet = ZNet.instance;
            if (znet == null || znet.HaveStopped || _isShuttingDown) return;

            bool hasPos = false;
            Vector3 pos = Vector3.zero;
            string playerName = peer.m_playerName ?? "";

            // Сначала пытаемся получить самую свежую позицию прямо из ZDO.
            var zdoman = ZDOMan.instance;
            if (zdoman != null && !peer.m_characterID.IsNone())
            {
                try
                {
                    var zdo = zdoman.GetZDO(peer.m_characterID);
                    if (zdo != null)
                    {
                        Vector3 livePos = zdo.GetPosition();
                        if (IsValidPosition(livePos))
                        {
                            pos = livePos;
                            hasPos = true;
                        }
                    }
                }
                catch { }
            }

            // Если ZDO уже очищен, берём из кэша последних известных позиций.
            lock (CacheLock)
            {
                if (PlayerCache.TryGetValue(peer.m_uid, out CachedPlayerState cached))
                {
                    if (!hasPos && cached.HasValidPosition)
                    {
                        pos = cached.Position;
                        hasPos = true;
                    }
                    if (string.IsNullOrEmpty(playerName) && !string.IsNullOrEmpty(cached.PlayerName))
                        playerName = cached.PlayerName;
                    PlayerCache.Remove(peer.m_uid);
                }
            }

            if (!hasPos) return;

            string biome = "Unknown";
            var worldGen = WorldGenerator.instance;
            if (worldGen != null)
            {
                try { biome = worldGen.GetBiome(pos).ToString(); } catch { biome = "Unknown"; }
            }

            string activeEvent = "";
            var randEv = RandEventSystem.instance;
            if (randEv != null)
            {
                try
                {
                    var ev = randEv.GetCurrentRandomEvent();
                    if (ev != null) activeEvent = ev.m_name ?? "";
                }
                catch { activeEvent = ""; }
            }

            DateTime nowUtc = DateTime.UtcNow;
            double secondsSinceLastSave = _lastWorldSaveUtc == DateTime.MinValue
                ? double.MaxValue
                : (nowUtc - _lastWorldSaveUtc).TotalSeconds;
            double secondsSinceLastEmergency = _lastEmergencySaveUtc == DateTime.MinValue
                ? double.MaxValue
                : (nowUtc - _lastEmergencySaveUtc).TotalSeconds;

            bool isRiskyBiome = IsRiskyBiome(biome);
            bool hasActiveEvent = !string.IsNullOrEmpty(activeEvent);
            bool isRisky = isRiskyBiome || hasActiveEvent || secondsSinceLastSave > RiskySaveAgeSeconds;

            bool triggeredSave = false;
            if (!PrefabGuardService.GuardTripped &&
                isRisky &&
                secondsSinceLastSave >= MinSaveAgeForEmergencySeconds &&
                secondsSinceLastEmergency >= EmergencyCooldownSeconds)
            {
                _pendingEmergencySave = true;
                _lastEmergencySaveUtc = nowUtc;
                triggeredSave = true;
                _logger?.LogWarning(string.Format(
                    CultureInfo.InvariantCulture,
                    "[ValheimPanelBridge] [RESCUE SAVE] Дисконнект в зоне риска: '{0}' ({1:0.0}, {2:0.0}, {3:0.0}), биом: {4}, событие: '{5}'. Запланирован спас-сейв на следующем кадре.",
                    playerName, pos.x, pos.y, pos.z, biome, activeEvent));
            }

            var card = new Dictionary<string, object>
            {
                { "timestampUtc", nowUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "playerName", playerName },
                { "peerUid", peer.m_uid },
                { "x", Math.Round(pos.x, 1) },
                { "y", Math.Round(pos.y, 1) },
                { "z", Math.Round(pos.z, 1) },
                { "biome", biome },
                { "activeEvent", activeEvent },
                { "triggeredEmergencySave", triggeredSave }
            };

            AppendAndRotateCard(card);
        }

        public static Dictionary<string, object> GetRecentCardsResponse(int limit)
        {
            int maxItems = limit > 0 ? limit : 20;
            var resultCards = new List<Dictionary<string, object>>();
            int totalStored;

            lock (CardsLock)
            {
                totalStored = Cards.Count;
                for (int i = Cards.Count - 1; i >= 0 && resultCards.Count < maxItems; i--)
                {
                    resultCards.Add(Cards[i]);
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "count", resultCards.Count },
                { "totalStored", totalStored },
                { "cards", resultCards }
            };
        }

        private static bool IsValidPosition(Vector3 pos)
        {
            if (float.IsNaN(pos.x) || float.IsNaN(pos.y) || float.IsNaN(pos.z)) return false;
            if (float.IsInfinity(pos.x) || float.IsInfinity(pos.y) || float.IsInfinity(pos.z)) return false;
            return true;
        }

        private static bool IsRiskyBiome(string biome)
        {
            if (string.IsNullOrEmpty(biome)) return false;
            return string.Equals(biome, "Ocean", StringComparison.OrdinalIgnoreCase)
                || string.Equals(biome, "AshLands", StringComparison.OrdinalIgnoreCase)
                || string.Equals(biome, "Mistlands", StringComparison.OrdinalIgnoreCase)
                || string.Equals(biome, "DeepNorth", StringComparison.OrdinalIgnoreCase);
        }

        private static void AppendAndRotateCard(Dictionary<string, object> card)
        {
            List<string> linesToWrite = null;
            lock (CardsLock)
            {
                Cards.Add(card);
                while (Cards.Count > MaxStoredCards)
                    Cards.RemoveAt(0);

                linesToWrite = new List<string>(Cards.Count);
                for (int i = 0; i < Cards.Count; i++)
                    linesToWrite.Add(MiniJson.Serialize(Cards[i]));
            }

            if (string.IsNullOrEmpty(_cardsFilePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(_cardsFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tmp = _cardsFilePath + ".tmp";
                File.WriteAllLines(tmp, linesToWrite.ToArray(), new UTF8Encoding(false));
                if (File.Exists(_cardsFilePath)) File.Delete(_cardsFilePath);
                File.Move(tmp, _cardsFilePath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [RESCUE SAVE] Ошибка записи rescue_cards.jsonl: " + ex.Message);
            }
        }

        private static void LoadExistingCards()
        {
            if (string.IsNullOrEmpty(_cardsFilePath) || !File.Exists(_cardsFilePath)) return;
            try
            {
                string[] lines = File.ReadAllLines(_cardsFilePath, Encoding.UTF8);
                lock (CardsLock)
                {
                    Cards.Clear();
                    int start = Math.Max(0, lines.Length - MaxStoredCards);
                    for (int i = start; i < lines.Length; i++)
                    {
                        string ln = lines[i];
                        if (string.IsNullOrWhiteSpace(ln)) continue;
                        var dict = PrefabGuardService.SimpleJsonReader.Parse(ln) as Dictionary<string, object>;
                        if (dict != null)
                            Cards.Add(dict);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("[ValheimPanelBridge] [RESCUE SAVE] Не удалось прочитать rescue_cards.jsonl: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(ZNet), nameof(ZNet.Disconnect), new Type[] { typeof(ZNetPeer) })]
    internal static class ZNetDisconnectRescuePatch
    {
        private static void Prefix(ZNetPeer peer)
        {
            try
            {
                RescueSaveService.OnPeerDisconnected(peer);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(ZNet), nameof(ZNet.Shutdown), new Type[] { typeof(bool) })]
    internal static class ZNetShutdownRescuePatch
    {
        private static void Prefix()
        {
            RescueSaveService.MarkShuttingDown();
        }
    }

    [HarmonyPatch(typeof(ZNet), nameof(ZNet.ShutdownWithoutSave), new Type[] { typeof(bool) })]
    internal static class ZNetShutdownWithoutSaveRescuePatch
    {
        private static void Prefix()
        {
            RescueSaveService.MarkShuttingDown();
        }
    }
}
