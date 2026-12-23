using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Реальная самодиагностика окружения, файлов мира, пароля, Doorstop, Gale и логов без заглушек.
    /// </summary>
    public static class DiagnosticsService
    {
        private static readonly Regex RxBepError = new(@"^\[(Error|Fatal)\s*:\s*([^\]]+)\]\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsNoisyHeadlessUnityError(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            return line.Contains("AsyncResourceUpload failed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("custom render path shader", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Hidden/VideoDecode", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Hidden/VideoComposite", StringComparison.OrdinalIgnoreCase)
                || line.Contains("video decode shader pass", StringComparison.OrdinalIgnoreCase)
                || line.Contains("video decode shader", StringComparison.OrdinalIgnoreCase)
                || line.Contains("HDR Render Texture not supported", StringComparison.OrdinalIgnoreCase)
                || line.Contains("SoundMixMan", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Missing audio clip", StringComparison.OrdinalIgnoreCase)
                || line.Contains("AmplifyOcclusion", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Failed to play intro cinematic", StringComparison.OrdinalIgnoreCase)
                || line.Contains("The image effect Main Camera", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Ambiguous asset name for path", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Custom networks JSON: skipped", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsTechnicalUnityLogNoise(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            if (IsNoisyHeadlessUnityError(line)) return true;

            if (line.Contains("NullGfxDevice", StringComparison.OrdinalIgnoreCase)
                || line.Contains("0xdecafbad", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Shader unsupported", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Fallback handler could not load library", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Fallback handler", StringComparison.OrdinalIgnoreCase)
                || line.Contains("BoxColliders does not support negative scale", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Failed to create agent", StringComparison.OrdinalIgnoreCase)
                || line.Contains("OnLevelWasLoaded", StringComparison.OrdinalIgnoreCase)
                || line.Contains("DontDestroyOnLoad", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Unloading unused Assets", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Initialize engine version", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Mono path[", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Mono config path", StringComparison.OrdinalIgnoreCase)
                || line.Contains("GfxDevice:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Creating OpenGL", StringComparison.OrdinalIgnoreCase)
                || line.Contains("UnloadTime:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Total: ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Setting breakpad minidump", StringComparison.OrdinalIgnoreCase)
                || line.Contains("dlopen failed trying to load", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if ((line.Contains("SteamAPI", StringComparison.OrdinalIgnoreCase)
                 || line.Contains("libsteam", StringComparison.OrdinalIgnoreCase))
                && !line.Contains("Fatal", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsLogStaleRelativeToSync(string logPath, ModSyncReport? syncReport, bool serverRunning)
        {
            if (serverRunning || syncReport == null || string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
                return false;
            try
            {
                DateTime syncUtc = GetSyncTimeUtc(syncReport);
                if (syncUtc == DateTime.MinValue) return false;
                DateTime logUtc = File.GetLastWriteTimeUtc(logPath);
                return logUtc < syncUtc.AddSeconds(-1);
            }
            catch
            {
                return false;
            }
        }

        public static WorldSaveFact InspectWorldSave(string worldsLocalDir, string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
            {
                return new WorldSaveFact
                {
                    Exists = false,
                    Summary = "Укажите имя игрового мира в настройках"
                };
            }

            string v1Dir = Path.Combine(worldsLocalDir, worldName);
            long totalBytes = 0;
            DateTime latest = DateTime.MinValue;
            bool found = false;

            if (Directory.Exists(v1Dir))
            {
                try
                {
                    var files = new DirectoryInfo(v1Dir).GetFiles("*", SearchOption.AllDirectories)
                        .Where(f => f.Extension.Equals(".fwl2", StringComparison.OrdinalIgnoreCase)
                                 || f.Extension.Equals(".db2", StringComparison.OrdinalIgnoreCase)
                                 || f.Extension.Equals(".chunk", StringComparison.OrdinalIgnoreCase)
                                 || f.Extension.Equals(".chunks", StringComparison.OrdinalIgnoreCase)
                                 || f.Extension.Equals(".ok", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (files.Any(f => f.Extension.Equals(".fwl2", StringComparison.OrdinalIgnoreCase)) &&
                        files.Any(f => f.Extension.Equals(".db2", StringComparison.OrdinalIgnoreCase)))
                    {
                        found = true;
                        totalBytes = files.Sum(f => f.Length);
                        latest = files.Max(f => f.LastWriteTime);
                    }
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("Diagnostics", ex, "проверка файлов мира 1.0");
                }
            }

            if (!found)
            {
                string fwl = Path.Combine(worldsLocalDir, worldName + ".fwl");
                string db = Path.Combine(worldsLocalDir, worldName + ".db");
                if (File.Exists(fwl) && File.Exists(db))
                {
                    var fi1 = new FileInfo(fwl);
                    var fi2 = new FileInfo(db);
                    found = true;
                    totalBytes = fi1.Length + fi2.Length;
                    latest = fi1.LastWriteTime > fi2.LastWriteTime ? fi1.LastWriteTime : fi2.LastWriteTime;
                }
            }

            if (found)
            {
                double mb = totalBytes / (1024.0 * 1024.0);
                string sizeText = mb >= 0.01 ? $"{mb:0.00} МБ" : $"{Math.Max(1, totalBytes / 1024)} КБ";
                return new WorldSaveFact
                {
                    Exists = true,
                    LastWriteLocal = latest,
                    TotalBytes = totalBytes,
                    Summary = $"Сохранение найдено: изменено {latest:dd.MM} в {latest:HH:mm}, {sizeText}"
                };
            }

            return new WorldSaveFact
            {
                Exists = false,
                Summary = "Новый мир: будет создан при первом запуске"
            };
        }

        public static DiagnosticsReport RunFullCheck(
            ServerConfig cfg,
            string serverBepInExDir,
            string worldsLocalDir,
            ModSyncReport? syncReport,
            bool serverRunning,
            bool pendingGaleSync,
            HostReadinessReport? hostReadiness = null,
            ZeroTierAdapterAudit? ztAudit = null)
        {
            var report = new DiagnosticsReport();

            // 1. valheim_server.exe
            string serverDir = cfg.ServerDir ?? "";
            report.ServerExeOk = !string.IsNullOrWhiteSpace(serverDir) && File.Exists(Path.Combine(serverDir, "valheim_server.exe"));
            if (!report.ServerExeOk)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Blocker,
                    Title = "Не найден сервер Valheim",
                    Message = "Файл valheim_server.exe не найден по указанному пути. Укажите папку Steam-сервера в настройках.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }

            // 2. Doorstop (winhttp.dll, doorstop_config.ini)
            string galeDir = cfg.GaleProfileDir ?? "";
            bool hasWinhttp = (!string.IsNullOrWhiteSpace(serverDir) && File.Exists(Path.Combine(serverDir, "winhttp.dll")))
                           || (!string.IsNullOrWhiteSpace(galeDir) && File.Exists(Path.Combine(galeDir, "winhttp.dll")));
            bool hasDoorstopCfg = (!string.IsNullOrWhiteSpace(serverDir) && File.Exists(Path.Combine(serverDir, "doorstop_config.ini")))
                               || (!string.IsNullOrWhiteSpace(galeDir) && File.Exists(Path.Combine(galeDir, "doorstop_config.ini")));
            report.DoorstopOk = hasWinhttp && hasDoorstopCfg;
            if (!report.DoorstopOk && report.ServerExeOk)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Blocker,
                    Title = "Не найден загрузчик Doorstop",
                    Message = "Отсутствуют winhttp.dll или doorstop_config.ini. Проверьте профиль Gale или папку сервера.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }

            // 3. Профиль Gale и data.sqlite3
            report.GaleProfileOk = !string.IsNullOrWhiteSpace(galeDir)
                                && File.Exists(Path.Combine(galeDir, @"BepInEx\core\BepInEx.Preloader.dll"));
            string? dbPath = GaleProfileService.FindGaleDatabasePath(galeDir);
            report.GaleDbOk = !string.IsNullOrEmpty(dbPath);
            if (!report.GaleProfileOk)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Blocker,
                    Title = "Профиль Gale недоступен",
                    Message = "Не найдена папка профиля Gale или в ней отсутствует BepInExPack_Valheim.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }
            else if (!report.GaleDbOk)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Title = "База данных Gale не найдена",
                    Message = "Файл data.sqlite3 не найден. Список модов будет читаться напрямую по папкам профиля.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }

            // 4. Реальные файлы мира
            report.WorldSave = InspectWorldSave(worldsLocalDir, cfg.WorldName);

            // 5. Валидация пароля Valheim
            string pwd = cfg.Password ?? "";
            if (pwd.Length > 0 && pwd.Length < 5)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Blocker,
                    Title = "Слишком короткий пароль",
                    Message = "Пароль Valheim должен содержать минимум 5 символов.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }
            else if (pwd.Length >= 5 && !string.IsNullOrWhiteSpace(cfg.WorldName) &&
                     cfg.WorldName.Contains(pwd, StringComparison.OrdinalIgnoreCase))
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Blocker,
                    Title = "Недопустимый пароль",
                    Message = "Valheim запрещает использовать пароль, который содержится в названии мира.",
                    TargetSection = "Settings",
                    Action = DiagnosticActionKind.OpenSettings,
                    ActionLabel = "Открыть настройки"
                });
            }

            // 6. Наличие _ValheimPanelBridge (при отсутствии пробуем автоустановку из корня рядом с exe)
            string bridgePath = Path.Combine(serverBepInExDir, @"plugins\_ValheimPanelBridge\ValheimPanelBridge.dll");
            if (!File.Exists(bridgePath))
            {
                string inferredToolsRoot = "";
                try { inferredToolsRoot = Path.GetDirectoryName(Path.GetFullPath(serverBepInExDir)) ?? ""; }
                catch { /* игнорируем некорректный путь */ }
                ServerManager.TryEnsureBridgeDeployed(inferredToolsRoot, serverBepInExDir);
            }

            report.BridgeOk = File.Exists(bridgePath);
            if (!report.BridgeOk)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Title = "Служебный модуль сервера не найден",
                    Message = "Отсутствует _ValheimPanelBridge\\ValheimPanelBridge.dll. Живые показатели и безопасное сохранение мира недоступны.",
                    TargetSection = "Console",
                    Action = DiagnosticActionKind.None,
                    ActionLabel = ""
                });
            }

            // 7. Актуальность синхронизации модов с Gale
            bool outOfSync = pendingGaleSync;
            if (!outOfSync && report.GaleProfileOk)
            {
                if (syncReport == null || string.IsNullOrWhiteSpace(syncReport.ProfileDir) ||
                    !PathsEqual(syncReport.ProfileDir, galeDir))
                {
                    outOfSync = true;
                }
                else
                {
                    DateTime syncTimeUtc = GetSyncTimeUtc(syncReport);
                    if (syncTimeUtc != DateTime.MinValue)
                    {
                        if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath) && File.GetLastWriteTimeUtc(dbPath) > syncTimeUtc.AddSeconds(3))
                        {
                            outOfSync = true;
                        }
                        else if (IsDirectoryNewer(Path.Combine(galeDir, @"BepInEx\plugins"), syncTimeUtc.AddSeconds(3)) ||
                                 IsDirectoryNewer(Path.Combine(galeDir, @"BepInEx\patchers"), syncTimeUtc.AddSeconds(3)))
                        {
                            outOfSync = true;
                        }
                    }
                }
            }

            if (outOfSync)
            {
                if (serverRunning)
                {
                    report.Issues.Add(new DiagnosticIssue
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Title = "Профиль Gale обновился",
                        Message = "Состав модов в Gale изменился. Новые файлы применятся автоматически при следующем запуске сервера.",
                        TargetSection = "Mods",
                        Action = DiagnosticActionKind.None,
                        ActionLabel = ""
                    });
                }
                else
                {
                    report.Issues.Add(new DiagnosticIssue
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Title = "Требуется синхронизация модов",
                        Message = "В профиле Gale обнаружены изменения. Синхронизируйте моды перед запуском сервера.",
                        TargetSection = "Mods",
                        Action = DiagnosticActionKind.SyncMods,
                        ActionLabel = "Синхронизировать"
                    });
                }
            }

            // 8. Реальные ошибки/проблемы зависимостей из last_sync_report.json
            if (syncReport?.Mods != null)
            {
                var broken = syncReport.Mods.Where(m => m.HasIssue).ToList();
                if (broken.Count > 0)
                {
                    string sample = broken[0].DisplayNameSafe;
                    report.Issues.Add(new DiagnosticIssue
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Title = $"Проблемы с модами ({broken.Count})",
                        Message = broken.Count == 1
                            ? $"{sample}: {broken[0].IssueMessage}"
                            : $"Обнаружены несовместимости или отсутствующие зависимости ({sample} и ещё {broken.Count - 1}).",
                        TargetSection = "Mods",
                        Action = DiagnosticActionKind.ShowModsProblems,
                        ActionLabel = "Открыть моды"
                    });
                }
            }

            // 9. Реальные ошибки [Error]/[Fatal] в server_bepinex\LogOutput.log (пропускаем, если лог старше последней синхронизации)
            string bepLog = Path.Combine(serverBepInExDir, "LogOutput.log");
            if (File.Exists(bepLog) && !IsLogStaleRelativeToSync(bepLog, syncReport, serverRunning))
            {
                try
                {
                    int realErrCount = 0;
                    string firstErr = "";
                    using var fs = new FileStream(bepLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8, true);
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (IsNoisyHeadlessUnityError(line)) continue;
                        var m = RxBepError.Match(line);
                        if (m.Success)
                        {
                            realErrCount++;
                            if (firstErr.Length == 0)
                                firstErr = $"{m.Groups[2].Value.Trim()}: {m.Groups[3].Value.Trim()}";
                        }
                    }

                    if (realErrCount > 0)
                    {
                        string shortErr = firstErr.Length > 110 ? firstErr[..110] + "..." : firstErr;
                        report.Issues.Add(new DiagnosticIssue
                        {
                            Severity = DiagnosticSeverity.Warning,
                            Title = $"Ошибки в журнале загрузчика ({realErrCount})",
                            Message = string.IsNullOrEmpty(shortErr)
                                ? "В LogOutput.log зафиксированы ошибки загрузки модов."
                                : shortErr,
                            TargetSection = "Console",
                            Action = DiagnosticActionKind.ShowProblemsTab,
                            ActionLabel = "Показать ошибку"
                        });
                    }
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("Diagnostics", ex, "чтение LogOutput.log");
                }
            }

            // 10. Ловушка профиля ZeroTier (Private -> Public)
            if (ztAudit?.IsPublicProfileTrap == true)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Title = "Ловушка сети ZeroTier (профиль Public)",
                    Message = string.IsNullOrWhiteSpace(ztAudit.TrapWarningRu)
                        ? "Адаптер ZeroTier переключился в профиль Public, и друзья могут не подключиться."
                        : ztAudit.TrapWarningRu,
                    TargetSection = "Console",
                    Action = DiagnosticActionKind.FixZeroTierPrivate,
                    ActionLabel = "Сделать Private (UAC)"
                });
            }

            // 11. Ожидающая перезагрузка Windows Update
            if (hostReadiness?.PendingReboot == true)
            {
                report.Issues.Add(new DiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Title = "Ожидается перезагрузка Windows Update",
                    Message = string.IsNullOrWhiteSpace(hostReadiness.PendingRebootMessage)
                        ? "Windows ожидает перезагрузку после обновлений."
                        : hostReadiness.PendingRebootMessage,
                    TargetSection = "Console",
                    Action = DiagnosticActionKind.OpenDoctor,
                    ActionLabel = "Открыть проверку"
                });
            }

            return report;
        }

        private static bool PathsEqual(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static DateTime GetSyncTimeUtc(ModSyncReport rep)
        {
            if (!string.IsNullOrWhiteSpace(rep.TimestampUtc) &&
                DateTime.TryParse(rep.TimestampUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dtUtc))
            {
                return dtUtc.ToUniversalTime();
            }
            if (!string.IsNullOrWhiteSpace(rep.TimestampLocal) &&
                DateTime.TryParse(rep.TimestampLocal, out DateTime dtLocal))
            {
                return dtLocal.ToUniversalTime();
            }
            return DateTime.MinValue;
        }

        private static bool IsDirectoryNewer(string dir, DateTime sinceUtc)
        {
            if (!Directory.Exists(dir)) return false;
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) > sinceUtc) return true;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    if (Directory.GetLastWriteTimeUtc(sub) > sinceUtc) return true;
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("Diagnostics", ex, "проверка времени изменения каталога");
            }
            return false;
        }
    }
}
