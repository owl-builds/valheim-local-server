using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Перехват вывода Terminal.AddString(string) во время синхронного выполнения команды в главном потоке Unity.
    /// </summary>
    internal static class CommandCaptureContext
    {
        private static readonly Regex RichTagRegex = new Regex("</?(?:color|b|i|size)(?:=[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static List<string> _capturedLines;

        public static bool IsCapturing => _capturedLines != null;

        public static void Begin()
        {
            _capturedLines = new List<string>();
        }

        public static void AddLine(string raw)
        {
            var list = _capturedLines;
            if (list == null || raw == null) return;
            string cleaned = RichTagRegex.Replace(raw, "").TrimEnd('\r', '\n');
            if (!string.IsNullOrWhiteSpace(cleaned))
                list.Add(cleaned);
        }

        public static List<string> End()
        {
            var list = _capturedLines ?? new List<string>();
            _capturedLines = null;
            return list;
        }
    }

    [HarmonyPatch(typeof(Terminal), nameof(Terminal.AddString), new Type[] { typeof(string) })]
    internal static class TerminalAddStringPatch
    {
        private static void Postfix(string text)
        {
            if (CommandCaptureContext.IsCapturing)
            {
                CommandCaptureContext.AddLine(text);
            }
        }
    }

    /// <summary>
    /// Выполнение реальных серверных действий против Valheim 1.0.32 API строго на главном потоке Unity.
    /// </summary>
    internal static class BridgeActions
    {
        private static readonly FieldInfo FieldHostSocket = typeof(ZNet).GetField("m_hostSocket", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldServerName = typeof(ZNet).GetField("m_ServerName", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldAdminList = typeof(ZNet).GetField("m_adminList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldBannedList = typeof(ZNet).GetField("m_bannedList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo FieldPermittedList = typeof(ZNet).GetField("m_permittedList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo MethodSendAdminList = typeof(ZNet).GetMethod("SendAdminList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo MethodCheckWhiteList = typeof(ZNet).GetMethod("CheckWhiteList", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo MethodSyncedListLoad = typeof(SyncedList).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static bool IsHostSocketOpen(ZNet znet)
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

        internal static string GetServerNameSafe()
        {
            try
            {
                return (FieldServerName?.GetValue(null) as string) ?? "";
            }
            catch
            {
                return "";
            }
        }

        public static Dictionary<string, object> GetStatus(double tickRate, double tickTimeMs, double maxTickTimeMs)
        {
            var znet = ZNet.instance;
            var env = EnvMan.instance;
            var randEv = RandEventSystem.instance;

            string state = "loading";
            bool isOpen = false;
            bool isSaving = false;
            string worldName = "";
            int maxPlayers = ZNet.ServerPlayerLimit > 0 ? ZNet.ServerPlayerLimit : 10;
            var players = new List<Dictionary<string, object>>();

            if (znet != null)
            {
                worldName = znet.GetWorldName() ?? "";
                isSaving = znet.IsSaving();
                isOpen = IsHostSocketOpen(znet);

                if (znet.HaveStopped)
                    state = "stopping";
                else if (isOpen)
                    state = "online";
                else
                    state = "loading";

                List<ZNetPeer> peers = null;
                try { peers = znet.GetConnectedPeers(); } catch { peers = null; }

                if (peers != null)
                {
                    foreach (var p in peers)
                    {
                        if (p == null) continue;
                        string hostName = "";
                        string endpoint = "";
                        int ping = -1;

                        if (p.m_socket != null)
                        {
                            try { hostName = p.m_socket.GetHostName() ?? ""; } catch { }
                            try { endpoint = p.m_socket.GetEndPointString() ?? ""; } catch { }
                            try
                            {
                                p.m_socket.GetConnectionQuality(out float _, out float _, out int rawPing, out float _, out float _);
                                ping = rawPing;
                            }
                            catch { ping = -1; }
                        }

                        bool isAdmin = false;
                        try
                        {
                            if (!string.IsNullOrEmpty(hostName))
                                isAdmin = znet.IsAdmin(hostName);
                        }
                        catch { }

                        players.Add(new Dictionary<string, object>
                        {
                            { "name", p.m_playerName ?? "" },
                            { "uid", p.m_uid },
                            { "playerId", p.m_playerID },
                            { "hostName", hostName },
                            { "endpoint", endpoint },
                            { "ping", ping },
                            { "isAdmin", isAdmin },
                            { "isReady", p.IsReady() }
                        });
                    }
                }
            }

            int day = 0;
            float dayFraction = 0f;
            string gameTimeText = "--:--";
            bool isDay = true;
            bool isNight = false;
            string envName = "";

            if (env != null && znet != null)
            {
                try
                {
                    day = env.GetDay();
                    dayFraction = env.GetDayFraction();
                    int totalMins = Mathf.Clamp((int)Math.Floor(dayFraction * 1440.0), 0, 1439);
                    gameTimeText = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", totalMins / 60, totalMins % 60);
                    isDay = EnvMan.IsDay();
                    isNight = EnvMan.IsNight();
                    var curEnv = env.GetCurrentEnvironment();
                    if (curEnv != null) envName = curEnv.m_name ?? "";
                }
                catch { }
            }

            string activeEvent = "";
            if (randEv != null)
            {
                try
                {
                    var ev = randEv.GetCurrentRandomEvent();
                    if (ev != null) activeEvent = ev.m_name ?? "";
                }
                catch { }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "state", state },
                { "worldOpen", isOpen },
                { "isSaving", isSaving },
                { "serverName", GetServerNameSafe() },
                { "worldName", worldName },
                { "day", day },
                { "dayFraction", dayFraction },
                { "gameTime", gameTimeText },
                { "isDay", isDay },
                { "isNight", isNight },
                { "environment", envName },
                { "activeEvent", activeEvent },
                { "tickRate", Math.Round(tickRate, 1) },
                { "tickTimeMs", Math.Round(tickTimeMs, 1) },
                { "maxTickTimeMs", Math.Round(maxTickTimeMs, 1) },
                { "uptimeSec", Math.Round(Time.realtimeSinceStartup, 1) },
                { "playerCount", players.Count },
                { "maxPlayers", maxPlayers },
                { "players", players },
                { "valheimVersion", Version.GetVersionString(false) },
                { "bridgeVersion", Plugin.PluginVersion },
                { "prefabGuardTripped", PrefabGuardService.GuardTripped },
                { "missingPrefabsCount", PrefabGuardService.MissingPrefabsCount },
                { "missingPluginsCount", PrefabGuardService.MissingPluginsCount },
                { "rescueCardsCount", RescueSaveService.CardsCount }
            };
        }

        public static Dictionary<string, object> RunGarbageCollect()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                long beforeBytes = GC.GetTotalMemory(false);
                Resources.UnloadUnusedAssets();
                GC.Collect();
                long afterBytes = GC.GetTotalMemory(false);
                sw.Stop();

                double beforeMb = Math.Round(beforeBytes / 1048576.0, 1);
                double afterMb = Math.Round(afterBytes / 1048576.0, 1);

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "managedBeforeMb", beforeMb },
                    { "managedAfterMb", afterMb },
                    { "message", string.Format(CultureInfo.InvariantCulture, "Очистка памяти выполнена за {0} мс ({1} -> {2} МБ управляемой кучи)", sw.ElapsedMilliseconds, beforeMb, afterMb) }
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "error", ex.Message }
                };
            }
        }

        public static Dictionary<string, object> SaveWorld(bool force = false)
        {
            var znet = ZNet.instance;
            if (znet == null || znet.HaveStopped)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "ZNet ещё не инициализирован или сервер останавливается" }
                };
            }

            if (znet.GetWorld() == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Мир ещё не загружен" }
                };
            }

            if (PrefabGuardService.GuardTripped && !force)
            {
                int missing = PrefabGuardService.MissingPrefabsCount;
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "blockedByPrefabGuard", true },
                    { "missingPrefabsCount", missing },
                    { "error", string.Format(CultureInfo.InvariantCulture, "Сохранение заблокировано Prefab Guard: пропало {0} префабов. Подтвердите новый эталон в панели, восстановите мод или передайте {{\"force\": true}}.", missing) }
                };
            }

            var sw = Stopwatch.StartNew();
            try
            {
                // Реальная сигнатура Valheim 1.0.32:
                // ZNet.Save(Boolean sync, Boolean saveOtherPlayerProfiles, Boolean waitForNextFrame)
                if (force)
                {
                    using (PrefabGuardService.EnterForceSaveScope())
                    {
                        znet.Save(true, true, false);
                    }
                }
                else
                {
                    znet.Save(true, true, false);
                }
                sw.Stop();
                RescueSaveService.NotifyWorldSaved();
                ChronicleTrackerService.SaveLiveState();

                uint saveNum = 0;
                try { saveNum = znet.GetWorld().SaveNumber(); } catch { }

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "worldName", znet.GetWorldName() ?? "" },
                    { "saveNumber", (long)saveNum },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "forced", force },
                    { "message", string.Format(CultureInfo.InvariantCulture, "Мир '{0}' сохранён (save #{1}) за {2} мс", znet.GetWorldName(), saveNum, sw.ElapsedMilliseconds) }
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "durationMs", sw.ElapsedMilliseconds },
                    { "error", ex.Message }
                };
            }
        }

        public static Dictionary<string, object> RunCommand(string rawCommand)
        {
            string cmd = (rawCommand ?? "").Trim();
            if (string.IsNullOrEmpty(cmd))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Пустая команда" },
                    { "output", new List<string>() }
                };
            }

            // Псевдо-команда "players" без аргумента: в Valheim ванильная "players [N]" задаёт множитель сложности,
            // а в консоли админ-панели "players" без аргумента логично показывает список онлайн-игроков.
            if (string.Equals(cmd, "players", StringComparison.OrdinalIgnoreCase))
            {
                var st = GetStatus(0.0, 0.0, 0.0);
                var lines = new List<string>();
                var plist = st["players"] as List<Dictionary<string, object>>;
                int cnt = plist?.Count ?? 0;
                lines.Add(string.Format(CultureInfo.InvariantCulture, "Игроков онлайн: {0} / {1}", cnt, st["maxPlayers"]));
                if (plist != null)
                {
                    for (int i = 0; i < plist.Count; i++)
                    {
                        var p = plist[i];
                        string role = (bool)p["isAdmin"] ? " [ADMIN]" : "";
                        lines.Add(string.Format(
                            CultureInfo.InvariantCulture,
                            "  {0}. {1}{2} | ID: {3} | Addr: {4} | Ping: {5} ms",
                            i + 1, p["name"], role, p["hostName"], p["endpoint"], p["ping"]
                        ));
                    }
                }
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "command", cmd },
                    { "output", lines }
                };
            }

            // Синхронное сохранение при вводе команды "save" в консоли, чтобы ответ сразу содержал факт записи.
            if (string.Equals(cmd, "save", StringComparison.OrdinalIgnoreCase))
            {
                var saveRes = SaveWorld();
                var outLines = new List<string>();
                if ((bool)saveRes["ok"])
                    outLines.Add(Convert.ToString(saveRes["message"], CultureInfo.InvariantCulture));
                else
                    outLines.Add("Ошибка сохранения: " + Convert.ToString(saveRes["error"], CultureInfo.InvariantCulture));

                return new Dictionary<string, object>
                {
                    { "ok", saveRes["ok"] },
                    { "command", cmd },
                    { "output", outLines }
                };
            }

            var console = Console.instance;
            var captured = new List<string>();
            var directLogCaptured = new List<string>();
            int mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;

            Application.LogCallback logHandler = (condition, stackTrace, type) =>
            {
                if (System.Threading.Thread.CurrentThread.ManagedThreadId != mainThreadId) return;
                if (string.IsNullOrWhiteSpace(condition)) return;
                // Избегаем дублей со строками Terminal.AddString, который вызывает ZLog.Log("Console: " + text)
                if (condition.Contains("Console: ")) return;
                directLogCaptured.Add(condition.Trim());
            };

            CommandCaptureContext.Begin();
            Application.logMessageReceived += logHandler;
            try
            {
                if (console != null)
                {
                    console.TryRunCommand(cmd, false, true);
                }
                else
                {
                    // Резерв, если Console.instance ещё не создан в текущей сцене
                    if (string.Equals(cmd, "sleep", StringComparison.OrdinalIgnoreCase) && EnvMan.instance != null)
                    {
                        EnvMan.instance.SkipToMorning();
                        CommandCaptureContext.AddLine("Запущена промотка времени до утра (SkipToMorning).");
                    }
                    else if (string.Equals(cmd, "stopevent", StringComparison.OrdinalIgnoreCase) && RandEventSystem.instance != null)
                    {
                        RandEventSystem.instance.ResetRandomEvent();
                        CommandCaptureContext.AddLine("Текущий рейд остановлен.");
                    }
                    else if (string.Equals(cmd, "randomevent", StringComparison.OrdinalIgnoreCase) && RandEventSystem.instance != null)
                    {
                        RandEventSystem.instance.StartRandomEvent();
                        CommandCaptureContext.AddLine("Запущен случайный рейд.");
                    }
                    else
                    {
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "command", cmd },
                            { "error", "Console.instance недоступен в текущей сцене" },
                            { "output", new List<string>() }
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                CommandCaptureContext.AddLine("Ошибка выполнения команды: " + ex.Message);
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "command", cmd },
                    { "error", ex.Message },
                    { "output", CommandCaptureContext.End() }
                };
            }
            finally
            {
                Application.logMessageReceived -= logHandler;
                captured = CommandCaptureContext.End();
            }

            foreach (string logLine in directLogCaptured)
            {
                if (!captured.Contains(logLine))
                    captured.Add(logLine);
            }

            if (captured.Count == 0)
            {
                captured.Add("Команда выполнена: " + cmd);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "command", cmd },
                { "output", captured }
            };
        }

        public static Dictionary<string, object> ModerationAction(string action, string target)
        {
            var znet = ZNet.instance;
            if (znet == null || znet.HaveStopped)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "ZNet не активен" }
                };
            }

            string cleanTarget = (target ?? "").Trim();
            if (string.IsNullOrEmpty(cleanTarget))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Не указан игрок (имя или SteamID)" }
                };
            }

            CommandCaptureContext.Begin();
            try
            {
                switch (action)
                {
                    case "kick":
                        znet.Kick(cleanTarget);
                        break;
                    case "ban":
                        znet.Ban(cleanTarget);
                        break;
                    case "unban":
                        znet.Unban(cleanTarget);
                        break;
                    default:
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "error", "Неизвестное действие: " + action }
                        };
                }
            }
            catch (Exception ex)
            {
                CommandCaptureContext.End();
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", ex.Message }
                };
            }

            var output = CommandCaptureContext.End();
            if (output.Count == 0)
                output.Add(string.Format(CultureInfo.InvariantCulture, "Выполнено {0} для '{1}'", action, cleanTarget));

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "action", action },
                { "target", cleanTarget },
                { "output", output }
            };
        }

        public static Dictionary<string, object> ReloadAccessLists()
        {
            var znet = ZNet.instance;
            if (znet == null || znet.HaveStopped)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "ZNet не активен" }
                };
            }

            try
            {
                foreach (var fi in new[] { FieldAdminList, FieldBannedList, FieldPermittedList })
                {
                    object sl = fi?.GetValue(znet);
                    if (sl != null && MethodSyncedListLoad != null)
                        MethodSyncedListLoad.Invoke(sl, null);
                }

                MethodSendAdminList?.Invoke(znet, null);
                MethodCheckWhiteList?.Invoke(znet, null);

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "message", "Списки adminlist/bannedlist/permittedlist перезагружены на сервере" }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", ex.Message }
                };
            }
        }
    }
}
