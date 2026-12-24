using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Серверная защита от случайных рейдов при малом онлайне (Улучшение №11).
    /// Блокирует запуск новых автоматических рейдов, если живых игроков онлайн меньше MinPlayersForRaids (по умолчанию 2).
    /// Ручные админ-команды (SetForcedEvent) не блокируются.
    /// </summary>
    public static class RaidGuardService
    {
        private const int DefaultMinPlayersForRaids = 2;

        private static ManualLogSource _log;
        private static string _configPath;
        private static DateTime _lastConfigWriteUtc = DateTime.MinValue;
        private static int _cachedMinPlayers = DefaultMinPlayersForRaids;

        public static void Initialize(ManualLogSource logger, string toolsRoot)
        {
            _log = logger;
            _configPath = string.IsNullOrEmpty(toolsRoot)
                ? string.Empty
                : Path.Combine(toolsRoot, "server_config.json");
            _lastConfigWriteUtc = DateTime.MinValue;
            _cachedMinPlayers = DefaultMinPlayersForRaids;
            ReloadConfigIfChanged(force: true);
            _log?.LogInfo($"RaidGuardService инициализирован: MinPlayersForRaids={_cachedMinPlayers}");
        }

        public static int GetMinPlayersForRaids()
        {
            ReloadConfigIfChanged(force: false);
            return _cachedMinPlayers;
        }

        private static void ReloadConfigIfChanged(bool force)
        {
            if (string.IsNullOrEmpty(_configPath))
            {
                return;
            }

            try
            {
                if (!File.Exists(_configPath))
                {
                    if (force)
                    {
                        _cachedMinPlayers = DefaultMinPlayersForRaids;
                    }
                    return;
                }

                DateTime writeUtc = File.GetLastWriteTimeUtc(_configPath);
                if (!force && writeUtc == _lastConfigWriteUtc)
                {
                    return;
                }

                _lastConfigWriteUtc = writeUtc;
                string json = File.ReadAllText(_configPath);
                Dictionary<string, string> flat = MiniJson.ParseFlatObject(json);
                if (flat.TryGetValue("MinPlayersForRaids", out string raw) && int.TryParse(raw, out int parsed) && parsed >= 0)
                {
                    _cachedMinPlayers = parsed;
                }
                else
                {
                    _cachedMinPlayers = DefaultMinPlayersForRaids;
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning("RaidGuardService: не удалось прочитать server_config.json: " + ex.Message);
            }
        }

        public static int CountOnlinePlayers()
        {
            ZNet znet = ZNet.instance;
            if (znet == null)
            {
                return 0;
            }

            int count = 0;
            List<ZNetPeer> peers = znet.GetPeers();
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    ZNetPeer peer = peers[i];
                    if (peer != null && peer.IsReady() && !peer.m_characterID.IsNone())
                    {
                        count++;
                    }
                }
            }

            if (!znet.IsDedicated() && Player.m_localPlayer != null)
            {
                count++;
            }

            return count;
        }

        public static bool ShouldBlockNewRaid(string reasonLabel)
        {
            ZNet znet = ZNet.instance;
            if (znet == null || !znet.IsServer())
            {
                return false;
            }

            int minPlayers = GetMinPlayersForRaids();
            if (minPlayers <= 0)
            {
                return false;
            }

            int online = CountOnlinePlayers();
            if (online < minPlayers)
            {
                _log?.LogInfo($"[RaidGuard] {reasonLabel} пропущен: игроков онлайн {online} < {minPlayers}.");
                return true;
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(RandEventSystem))]
    internal static class RandEventGuardPatch
    {
        [HarmonyPatch(nameof(RandEventSystem.StartRandomEvent))]
        [HarmonyPrefix]
        private static bool PrefixStartRandomEvent()
        {
            return !RaidGuardService.ShouldBlockNewRaid("Случайный рейд");
        }

        [HarmonyPatch("SetRandomEvent", new[] { typeof(RandomEvent), typeof(Vector3) })]
        [HarmonyPrefix]
        private static bool PrefixSetRandomEvent(RandomEvent ev)
        {
            if (ev == null)
            {
                return true;
            }

            return !RaidGuardService.ShouldBlockNewRaid($"Новый рейд '{ev.m_name}'");
        }
    }
}
