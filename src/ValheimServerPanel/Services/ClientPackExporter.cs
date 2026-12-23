using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    public sealed class ClientPackModEntry
    {
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("author")] public string Author { get; set; } = "";
        [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
        [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "Local";
        [JsonPropertyName("category")] public string Category { get; set; } = "Контентный";
        [JsonPropertyName("isBaseFramework")] public bool IsBaseFramework { get; set; }
        [JsonPropertyName("configFileName")] public string ConfigFileName { get; set; } = "";
    }

    public sealed class ZeroTierNetworkInfo
    {
        public bool Connected { get; set; }
        public string AdapterName { get; set; } = "";
        public string IpAddress { get; set; } = "";
        public string SubnetMask { get; set; } = "";
        public int Mtu { get; set; }
        public string NetworkId { get; set; } = "";
        public string NetworkName { get; set; } = "";
        public string StatusText { get; set; } = "Не подключен";
    }

    public sealed class ClientInviteOptions
    {
        public bool HidePassword { get; set; }
        public bool UseLanAsPrimary { get; set; }
        public bool IncludeLanFallback { get; set; } = true;
        public bool IncludeZeroTierNetworkId { get; set; } = true;
    }

    public sealed class ClientSyncPackResult
    {
        public bool Ok { get; init; }
        public string ArchivePath { get; init; } = "";
        public string ExportsDir { get; init; } = "";
        public long SizeBytes { get; init; }
        public int ModCount { get; init; }
        public int ConfigCount { get; init; }
        public int TranslationCount { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// Экспортёр приглашений для друзей (Telegram / Discord) и готовых ZIP-пакетов конфигов и русских переводов.
    /// </summary>
    public sealed class ClientPackExporter
    {
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_OPEN_READONLY = 1;
        private const int SQLITE_OPEN_READWRITE = 2;

        private static readonly JsonSerializerOptions JsonReadOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions JsonWriteOpts = new()
        {
            WriteIndented = true
        };

        private static readonly Regex RxHexNetworkId = new(@"\b[0-9a-fA-F]{16}\b", RegexOptions.Compiled);
        private static readonly Regex RxPkgWithVersion = new(@"^([^-]+)-(.+)-(\d+\.\d+\.\d+(?:[-+.\w]*)?)$", RegexOptions.Compiled);

        private static readonly HashSet<string> BaseFrameworkTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "Jotunn",
            "ServerSync",
            "YamlDotNet",
            "JsonDotNET",
            "Newtonsoft",
            "HookGenPatcher",
            "MMHOOK",
            "BepInExPack",
            "ValheimLib",
            "PieceManager",
            "ItemManager",
            "CreatureManager",
            "LocalizationManager",
            "Zen_ModLib",
            "SoftReferenceableAssets",
            "ConfigurationManager",
            "StartupAccelerator"
        };

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr pStmt, int iCol);

        private readonly string _toolsRoot;
        public string ExportsDir => Path.Combine(_toolsRoot, "exports");
        private string ServerConfigDir => Path.Combine(_toolsRoot, "server_bepinex", "config");
        private string LastSyncReportPath => Path.Combine(_toolsRoot, "logs", "last_sync_report.json");

        public ClientPackExporter(string toolsRoot)
        {
            _toolsRoot = toolsRoot;
        }

        public static ZeroTierNetworkInfo DetectZeroTierNetworkInfo(NetworkDiagnosticResult? netDiag = null)
        {
            var info = new ZeroTierNetworkInfo();

            if (netDiag != null && netDiag.ZeroTierConnected)
            {
                info.Connected = true;
                info.IpAddress = netDiag.ZeroTierIp;
                info.AdapterName = netDiag.ZeroTierAdapter;
                info.StatusText = "Подключен";
            }

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    string nameDesc = $"{nic.Name} {nic.Description}";
                    if (!nameDesc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase))
                        continue;

                    info.AdapterName = nic.Name;
                    var ipProps = nic.GetIPProperties();
                    try
                    {
                        info.Mtu = ipProps.GetIPv4Properties()?.Mtu ?? 0;
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("ClientPackExporter", ex);
                    }

                    var v4 = ipProps.UnicastAddresses
                        .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork &&
                                             !IPAddress.IsLoopback(u.Address) &&
                                             !IsApipa(u.Address));

                    if (nic.OperationalStatus == OperationalStatus.Up && v4 != null)
                    {
                        info.Connected = true;
                        info.IpAddress = v4.Address.ToString();
                        info.SubnetMask = v4.IPv4Mask?.ToString() ?? "";
                        info.StatusText = "Подключен";
                        break;
                    }

                    info.StatusText = nic.OperationalStatus == OperationalStatus.Up
                        ? "Без IPv4-адреса"
                        : "Адаптер отключен";
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
            }

            // 1. Быстрый способ без запуска процессов: файлы сетей в %PROGRAMDATA%\ZeroTier\One\networks.d\
            TryReadZeroTierNetworksDir(info);

            // 2. Фолбэк: zerotier-cli listnetworks (с жёстким таймаутом 2 с)
            if (string.IsNullOrEmpty(info.NetworkId))
                TryQueryZeroTierCli(info);

            return info;
        }

        private static void TryReadZeroTierNetworksDir(ZeroTierNetworkInfo info)
        {
            try
            {
                string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                string netDir = Path.Combine(progData, "ZeroTier", "One", "networks.d");
                if (!Directory.Exists(netDir)) return;

                var confFiles = Directory.GetFiles(netDir, "*.conf")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToList();

                foreach (string file in confFiles)
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (stem.Length == 16 && RxHexNetworkId.IsMatch(stem))
                    {
                        info.NetworkId = stem.ToLowerInvariant();
                        try
                        {
                            foreach (string line in File.ReadLines(file, Encoding.UTF8))
                            {
                                if (line.StartsWith("n=", StringComparison.OrdinalIgnoreCase))
                                {
                                    info.NetworkName = line[2..].Trim();
                                    break;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            PanelDiagLog.Warn("ClientPackExporter", ex);
                        }
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
            }
        }

        private static void TryQueryZeroTierCli(ZeroTierNetworkInfo info)
        {
            string[] candidates =
            {
                "zerotier-cli.bat",
                "zerotier-cli",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"ZeroTier\One\zerotier-cli.bat"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"ZeroTier\One\zerotier-cli.bat")
            };

            string? cli = candidates.FirstOrDefault(c => !Path.IsPathRooted(c) || File.Exists(c));
            if (string.IsNullOrEmpty(cli)) return;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = cli,
                    Arguments = "listnetworks",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc == null) return;

                if (!proc.WaitForExit(2000))
                {
                    try { proc.Kill(); } catch (Exception ex) { PanelDiagLog.Warn("ClientPackExporter", ex); }
                    return;
                }

                string output = proc.StandardOutput.ReadToEnd();
                foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.Contains("200 listnetworks", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var match = RxHexNetworkId.Match(line);
                    if (match.Success)
                    {
                        info.NetworkId = match.Value.ToLowerInvariant();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
            }
        }

        public List<ClientPackModEntry> ReadActiveMods(ServerConfig config)
        {
            var result = new List<ClientPackModEntry>();
            var byPackageId = new Dictionary<string, ClientPackModEntry>(StringComparer.OrdinalIgnoreCase);

            // 1. Читаем из базы Gale (data.sqlite3, колонка mods с учётом Thunderstore и Hexium)
            string? dbPath = GaleProfileService.FindGaleDatabasePath(config.GaleProfileDir);
            if (!string.IsNullOrEmpty(dbPath))
            {
                try
                {
                    string? rawModsJson = QueryProfileModsJson(dbPath, config.GaleProfileDir);
                    if (!string.IsNullOrWhiteSpace(rawModsJson))
                    {
                        ParseGaleModsJson(rawModsJson, result, byPackageId);
                    }
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("ClientPackExporter", ex);
                }
            }

            // 2. Обогащаем сведениями из last_sync_report.json (или используем как фолбэк)
            ModSyncReport? report = LoadLastSyncReport();
            if (report?.Mods != null)
            {
                foreach (var item in report.Mods)
                {
                    if (item.IsInternalBridge) continue;
                    string pkgId = item.PackageId ?? "";
                    if (string.IsNullOrWhiteSpace(pkgId)) continue;
                    if (IsExcludedSystemPackage(pkgId)) continue;

                    if (byPackageId.TryGetValue(pkgId, out var existing))
                    {
                        if (string.IsNullOrWhiteSpace(existing.Version) && !string.IsNullOrWhiteSpace(item.Version))
                            existing.Version = item.Version;
                        if (string.Equals(existing.Source, "Local", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Source))
                            existing.Source = NormalizeSourceName(item.Source);
                        if (!string.IsNullOrWhiteSpace(item.DisplayName))
                            existing.DisplayName = item.DisplayName;
                        if (!string.IsNullOrWhiteSpace(item.Author))
                            existing.Author = item.Author;
                        if (!string.IsNullOrWhiteSpace(item.ConfigFileName))
                            existing.ConfigFileName = item.ConfigFileName;
                    }
                    else if (result.Count == 0 || !string.IsNullOrEmpty(pkgId))
                    {
                        // Если БД Gale не прочиталась, наполняем полностью из отчёта синка
                        if (dbPath == null || byPackageId.Count == 0)
                        {
                            var entry = BuildModEntry(
                                displayName: string.IsNullOrWhiteSpace(item.DisplayName) ? pkgId : item.DisplayName,
                                author: item.Author ?? "",
                                packageId: pkgId,
                                fullName: string.IsNullOrWhiteSpace(item.FullName) ? pkgId : item.FullName,
                                version: item.Version ?? "",
                                source: NormalizeSourceName(item.Source),
                                configFileName: item.ConfigFileName ?? "");
                            byPackageId[pkgId] = entry;
                            result.Add(entry);
                        }
                    }
                }
            }

            // 3. Фолбэк: сканирование папок plugins и patchers в профиле Gale
            if (result.Count == 0 && !string.IsNullOrWhiteSpace(config.GaleProfileDir))
            {
                ScanProfileFolders(config.GaleProfileDir, result, byPackageId);
            }

            return result
                .OrderByDescending(m => m.IsBaseFramework)
                .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public string BuildInviteCard(
            ServerConfig config,
            NetworkDiagnosticResult netDiag,
            ClientInviteOptions options)
        {
            var zt = DetectZeroTierNetworkInfo(netDiag);
            var mods = ReadActiveMods(config);
            var baseMods = mods.Where(m => m.IsBaseFramework).ToList();
            var contentMods = mods.Where(m => !m.IsBaseFramework).ToList();

            string primaryAddress;
            string secondaryAddress = "";
            if (options.UseLanAsPrimary)
            {
                primaryAddress = !string.IsNullOrWhiteSpace(netDiag.LanIp)
                    ? $"{netDiag.LanIp}:{config.Port}"
                    : (!string.IsNullOrWhiteSpace(zt.IpAddress) ? $"{zt.IpAddress}:{config.Port}" : $"<IP_СЕРВЕРА>:{config.Port}");
                if (options.IncludeLanFallback && !string.IsNullOrWhiteSpace(zt.IpAddress))
                    secondaryAddress = $"ZeroTier: {zt.IpAddress}:{config.Port}";
            }
            else
            {
                primaryAddress = !string.IsNullOrWhiteSpace(zt.IpAddress)
                    ? $"{zt.IpAddress}:{config.Port}"
                    : (!string.IsNullOrWhiteSpace(netDiag.LanIp) ? $"{netDiag.LanIp}:{config.Port}" : $"<IP_ZEROTIER>:{config.Port}");
                if (options.IncludeLanFallback && !string.IsNullOrWhiteSpace(netDiag.LanIp) && !string.IsNullOrWhiteSpace(zt.IpAddress))
                    secondaryAddress = $"LAN (домашняя сеть): {netDiag.LanIp}:{config.Port}";
            }

            string passwordText = options.HidePassword
                ? "******** (спроси у хоста)"
                : (string.IsNullOrEmpty(config.Password) ? "(без пароля)" : config.Password);

            var sb = new StringBuilder();
            sb.AppendLine($"=== ПРИГЛАШЕНИЕ НА СЕРВЕР VALHEIM: {config.ServerName} ===");
            sb.AppendLine($"Мир: {config.WorldName}");
            sb.AppendLine($"Адрес подключения: {primaryAddress}");
            if (!string.IsNullOrWhiteSpace(secondaryAddress))
                sb.AppendLine($"Запасной адрес: {secondaryAddress}");
            sb.AppendLine($"Пароль: {passwordText}");
            if (options.IncludeZeroTierNetworkId && !string.IsNullOrWhiteSpace(zt.NetworkId))
            {
                string netName = string.IsNullOrWhiteSpace(zt.NetworkName) ? "" : $" ({zt.NetworkName})";
                sb.AppendLine($"ID сети ZeroTier: {zt.NetworkId}{netName}");
            }

            sb.AppendLine();
            sb.AppendLine("Как зайти (4 шага):");
            sb.AppendLine("1. Вступи в сеть ZeroTier (поставь ZeroTier One и нажми \"Подключиться к сети\" с ID выше).");
            sb.AppendLine("2. Поставь Gale Mod Manager и создай/импортируй наш профиль сборки.");
            sb.AppendLine("3. Распакуй архив ClientSyncPack_*.zip в папку BepInEx твоего профиля (конфиги и русские переводы).");
            sb.AppendLine($"4. Нажми \"Запустить с модами\" в Gale, зайди в \"Присоединиться по IP\" и введи {primaryAddress}.");

            sb.AppendLine();
            sb.AppendLine($"Состав сборки ({mods.Count} активных модов):");

            if (baseMods.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"[Базовые библиотеки - {baseMods.Count}]");
                foreach (var m in baseMods)
                    sb.AppendLine(FormatModLine(m));
            }

            if (contentMods.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"[Контентные и геймплейные моды - {contentMods.Count}]");
                foreach (var m in contentMods)
                    sb.AppendLine(FormatModLine(m));
            }

            if (mods.Count == 0)
                sb.AppendLine("- Список модов пока пуст (проверь профиль Gale или выполни синхронизацию).");

            return sb.ToString().TrimEnd();
        }

        public async Task<ClientSyncPackResult> ExportClientSyncPackAsync(
            ServerConfig config,
            NetworkDiagnosticResult? netDiag = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() => ExportCore(config, netDiag, ct), ct).ConfigureAwait(false);
        }

        private ClientSyncPackResult ExportCore(ServerConfig config, NetworkDiagnosticResult? netDiag, CancellationToken ct)
        {
            try
            {
                Directory.CreateDirectory(ExportsDir);

                string safeName = MakeSafeFileName(string.IsNullOrWhiteSpace(config.ServerName) ? "Valheim" : config.ServerName);
                string archiveName = $"ClientSyncPack_{safeName}_{DateTime.Now:yyyy-MM-dd_HHmm}.zip";
                string archivePath = Path.Combine(ExportsDir, archiveName);
                if (File.Exists(archivePath))
                    archiveName = $"ClientSyncPack_{safeName}_{DateTime.Now:yyyy-MM-dd_HHmmss}.zip";
                archivePath = Path.Combine(ExportsDir, archiveName);

                var mods = ReadActiveMods(config);
                var zt = DetectZeroTierNetworkInfo(netDiag);

                // Собираем конфиги: сначала из профиля Gale, затем поверх накладываем серверные .cfg
                var configFilesMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string galeBepInEx = !string.IsNullOrWhiteSpace(config.GaleProfileDir)
                    ? Path.Combine(config.GaleProfileDir, "BepInEx")
                    : "";
                string galeConfigDir = !string.IsNullOrWhiteSpace(galeBepInEx)
                    ? Path.Combine(galeBepInEx, "config")
                    : "";

                CollectCfgFiles(galeConfigDir, configFilesMap);
                CollectCfgFiles(ServerConfigDir, configFilesMap);

                // Собираем файлы русских переводов из профиля Gale
                var translationFilesMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(galeBepInEx) && Directory.Exists(galeBepInEx))
                    CollectTranslationFiles(galeBepInEx, translationFilesMap);

                int configCount = 0;
                int translationCount = 0;

                using (var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
                {
                    ct.ThrowIfCancellationRequested();

                    // 1. manifest_mods.json
                    var manifestObj = new
                    {
                        generatedAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        serverName = config.ServerName,
                        worldName = config.WorldName,
                        port = config.Port,
                        zeroTierNetworkId = zt.NetworkId,
                        zeroTierIp = zt.IpAddress,
                        modCount = mods.Count,
                        mods
                    };
                    WriteTextEntry(zip, "manifest_mods.json", JsonSerializer.Serialize(manifestObj, JsonWriteOpts));

                    // 2. mods_list.txt
                    var modsListSb = new StringBuilder();
                    modsListSb.AppendLine($"Сервер: {config.ServerName}");
                    modsListSb.AppendLine($"Сформировано: {DateTime.Now:dd.MM.yyyy HH:mm}");
                    modsListSb.AppendLine($"Активных модов: {mods.Count}");
                    modsListSb.AppendLine();
                    foreach (var m in mods)
                        modsListSb.AppendLine(FormatModLine(m));
                    WriteTextEntry(zip, "mods_list.txt", modsListSb.ToString());

                    // 3. КАК_УСТАНОВИТЬ.txt
                    WriteTextEntry(zip, "КАК_УСТАНОВИТЬ.txt", BuildReadmeText(config, zt, mods.Count, configFilesMap.Count, translationFilesMap.Count));

                    // 4. Актуальные .cfg (Gale + наложенные серверные)
                    foreach (var kv in configFilesMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        string entryName = "BepInEx/config/" + kv.Key.Replace('\\', '/');
                        AddFileEntrySafe(zip, kv.Value, entryName);
                        configCount++;
                    }

                    // 5. Русские переводы (Translations, *Russian*.json, *.Russian.yml/yaml)
                    foreach (var kv in translationFilesMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        ct.ThrowIfCancellationRequested();
                        string entryName = "BepInEx/" + kv.Key.Replace('\\', '/');
                        AddFileEntrySafe(zip, kv.Value, entryName);
                        translationCount++;
                    }

                    // 6. Встроенный 2-секундный чекер готовности клиента друга [B-03]
                    bool preflightOk = false;
                    try
                    {
                        var preflight = new ClientPreflightGenerator(_toolsRoot);
                        preflight.AddPreflightFilesToArchive(
                            zip,
                            config.ServerDir,
                            config.GaleProfileDir,
                            Path.Combine(_toolsRoot, "server_bepinex"));
                        preflightOk = true;
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("ClientPackExporter", ex);
                    }

                    if (preflightOk)
                    {
                        WriteTextEntry(zip, "ПОДСКАЗКА_ПРОВЕРКИ.txt", "Перед запуском игры распакуйте архив и запустите Проверить_Готовность_К_Игре.bat (проверка займёт 2 секунды).");
                    }
                }

                long sizeBytes = new FileInfo(archivePath).Length;
                return new ClientSyncPackResult
                {
                    Ok = true,
                    ArchivePath = archivePath,
                    ExportsDir = ExportsDir,
                    SizeBytes = sizeBytes,
                    ModCount = mods.Count,
                    ConfigCount = configCount,
                    TranslationCount = translationCount,
                    Message = $"Архив готов: {archiveName} ({FormatBytes(sizeBytes)}). Модов: {mods.Count}, конфигов: {configCount}, переводов: {translationCount} + 2-секундный чекер готовности."
                };
            }
            catch (Exception ex)
            {
                return new ClientSyncPackResult
                {
                    Ok = false,
                    ExportsDir = ExportsDir,
                    Message = "Ошибка сборки архива: " + ex.Message
                };
            }
        }

        private static string BuildReadmeText(
            ServerConfig config,
            ZeroTierNetworkInfo zt,
            int modCount,
            int cfgCount,
            int translationCount)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"ПАКЕТ СИНХРОНИЗАЦИИ ДЛЯ ДРУЗЕЙ: {config.ServerName}");
            sb.AppendLine($"Сформировано: {DateTime.Now:dd.MM.yyyy HH:mm}");
            sb.AppendLine($"Содержимое: список из {modCount} модов, конфигов: {cfgCount}, файлов переводов: {translationCount}.");
            sb.AppendLine();
            sb.AppendLine("ПОШАГОВАЯ ИНСТРУКЦИЯ:");
            sb.AppendLine("1. Установите ZeroTier One и вступите в сеть сервера.");
            if (!string.IsNullOrWhiteSpace(zt.NetworkId))
                sb.AppendLine($"   ID сети ZeroTier: {zt.NetworkId}");
            sb.AppendLine("2. Установите Gale Mod Manager и установите моды из файла mods_list.txt (или импортируйте профиль от хоста).");
            sb.AppendLine("3. Откройте папку профиля в Gale (меню профиля -> Open folder).");
            sb.AppendLine("4. Распакуйте папку BepInEx из этого архива поверх папки BepInEx в профиле с заменой файлов.");
            sb.AppendLine("   (Это подложит актуальные настройки модов и русские переводы.)");
            sb.AppendLine("5. Запустите Проверить_Готовность_К_Игре.bat: за 2 секунды скрипт проверит совпадение версий модов с сервером.");
            sb.AppendLine("6. Запустите игру кнопкой \"Запустить с модами\" в Gale.");
            string addr = !string.IsNullOrWhiteSpace(zt.IpAddress) ? $"{zt.IpAddress}:{config.Port}" : $"<IP_ХОСТА>:{config.Port}";
            sb.AppendLine($"7. Подключитесь по IP: {addr} (пароль уточните у хоста).");
            sb.AppendLine();
            sb.AppendLine("Файлы в архиве:");
            sb.AppendLine("- Проверить_Готовность_К_Игре.bat : запуск 2-секундного чекера готовности клиента");
            sb.AppendLine("- check_client.ps1                : скрипт сверки SHA-256 и версий модов");
            sb.AppendLine("- modpack_manifest.json           : эталонный манифест серверной сборки");
            sb.AppendLine("- manifest_mods.json              : структурированный манифест модов (имя, автор, версия, Thunderstore/Hexium)");
            sb.AppendLine("- mods_list.txt                   : удобный текстовый список модов");
            sb.AppendLine("- BepInEx/config/                 : актуальные .cfg с сервера");
            sb.AppendLine("- BepInEx/...                     : найденные файлы русских переводов");
            return sb.ToString();
        }

        private static void CollectCfgFiles(string dir, Dictionary<string, string> map)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            try
            {
                foreach (string file in Directory.GetFiles(dir, "*.cfg", SearchOption.AllDirectories))
                {
                    string fileName = Path.GetFileName(file);
                    if (fileName.Contains("panelbridge", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string rel = Path.GetRelativePath(dir, file);
                    map[rel] = file;
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
            }
        }

        private static void CollectTranslationFiles(string galeBepInExDir, Dictionary<string, string> map)
        {
            try
            {
                foreach (string file in Directory.GetFiles(galeBepInExDir, "*.*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(galeBepInExDir, file);
                    if (rel.StartsWith("cache" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("core" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (rel.Contains("ValheimPanelBridge", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ext = Path.GetExtension(file);
                    if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".yml", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".loc", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fileName = Path.GetFileName(file);
                    bool inTranslationsFolder = rel.Contains($"{Path.DirectorySeparatorChar}Translations{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
                    bool isRussianFile = fileName.Contains("Russian", StringComparison.OrdinalIgnoreCase);
                    bool isDirectTranslationJson = fileName.Equals("betterarchery_translations.json", StringComparison.OrdinalIgnoreCase) ||
                                                   fileName.Equals("BetterArcheryRecipes.json", StringComparison.OrdinalIgnoreCase);

                    if (inTranslationsFolder || isRussianFile || isDirectTranslationJson)
                    {
                        map[rel] = file;
                    }
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
            }
        }

        private static void WriteTextEntry(ZipArchive zip, string entryName, string text)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(text);
        }

        private static void AddFileEntrySafe(ZipArchive zip, string sourcePath, string entryName)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = entry.Open();
            src.CopyTo(dst);
        }

        private ModSyncReport? LoadLastSyncReport()
        {
            try
            {
                if (!File.Exists(LastSyncReportPath)) return null;
                string json = File.ReadAllText(LastSyncReportPath, Encoding.UTF8);
                return JsonSerializer.Deserialize<ModSyncReport>(json, JsonReadOpts);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
                return null;
            }
        }

        private static void ParseGaleModsJson(
            string rawJson,
            List<ClientPackModEntry> result,
            Dictionary<string, ClientPackModEntry> byPackageId)
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return;

            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object) continue;

                bool enabled = true;
                if (elem.TryGetProperty("enabled", out var enProp) && enProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    enabled = enProp.GetBoolean();
                if (!enabled) continue;

                string fullName = "";
                if (elem.TryGetProperty("fullName", out var fnProp) && fnProp.ValueKind == JsonValueKind.String)
                    fullName = fnProp.GetString() ?? "";
                else if (elem.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String)
                    fullName = nProp.GetString() ?? "";

                if (string.IsNullOrWhiteSpace(fullName)) continue;

                string backend = "Local";
                if (elem.TryGetProperty("backend", out var bProp) && bProp.ValueKind == JsonValueKind.String)
                    backend = bProp.GetString() ?? "Local";

                var (author, displayName, packageId, version) = ParseFullName(fullName);
                if (IsExcludedSystemPackage(packageId)) continue;
                if (byPackageId.ContainsKey(packageId)) continue;

                var entry = BuildModEntry(
                    displayName: displayName,
                    author: author,
                    packageId: packageId,
                    fullName: fullName,
                    version: version,
                    source: NormalizeSourceName(backend),
                    configFileName: "");

                byPackageId[packageId] = entry;
                result.Add(entry);
            }
        }

        private static void ScanProfileFolders(
            string profileDir,
            List<ClientPackModEntry> result,
            Dictionary<string, ClientPackModEntry> byPackageId)
        {
            foreach (string sub in new[] { "plugins", "patchers" })
            {
                string dir = Path.Combine(profileDir, "BepInEx", sub);
                if (!Directory.Exists(dir)) continue;

                try
                {
                    foreach (string modDir in Directory.GetDirectories(dir))
                    {
                        string folderName = Path.GetFileName(modDir);
                        if (folderName.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsExcludedSystemPackage(folderName)) continue;
                        if (byPackageId.ContainsKey(folderName)) continue;

                        string display = folderName;
                        string version = "";
                        string author = "";

                        string manifestPath = Path.Combine(modDir, "manifest.json");
                        if (File.Exists(manifestPath))
                        {
                            try
                            {
                                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                                if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                                    display = n.GetString() ?? display;
                                if (doc.RootElement.TryGetProperty("version_number", out var v) && v.ValueKind == JsonValueKind.String)
                                    version = v.GetString() ?? "";
                                if (doc.RootElement.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.String)
                                    author = a.GetString() ?? "";
                            }
                            catch (Exception ex)
                            {
                                PanelDiagLog.Warn("ClientPackExporter", ex);
                            }
                        }

                        var entry = BuildModEntry(display, author, folderName, folderName, version, "Local", "");
                        byPackageId[folderName] = entry;
                        result.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("ClientPackExporter", ex);
                }
            }
        }

        private static (string Author, string DisplayName, string PackageId, string Version) ParseFullName(string fullName)
        {
            var match = RxPkgWithVersion.Match(fullName.Trim());
            if (match.Success)
            {
                string author = match.Groups[1].Value;
                string name = match.Groups[2].Value;
                string version = match.Groups[3].Value;
                return (author, name.Replace('_', ' '), $"{author}-{name}", version);
            }

            int dash = fullName.IndexOf('-');
            if (dash > 0 && dash < fullName.Length - 1)
            {
                string author = fullName[..dash];
                string name = fullName[(dash + 1)..];
                return (author, name.Replace('_', ' '), fullName, "");
            }

            return ("", fullName.Replace('_', ' '), fullName, "");
        }

        private static ClientPackModEntry BuildModEntry(
            string displayName,
            string author,
            string packageId,
            string fullName,
            string version,
            string source,
            string configFileName)
        {
            bool isBase = BaseFrameworkTokens.Any(tok =>
                packageId.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains(tok, StringComparison.OrdinalIgnoreCase));

            return new ClientPackModEntry
            {
                DisplayName = displayName,
                Author = author,
                PackageId = packageId,
                FullName = fullName,
                Version = version,
                Source = source,
                IsBaseFramework = isBase,
                Category = isBase ? "Базовый" : "Контентный",
                ConfigFileName = configFileName
            };
        }

        private static bool IsExcludedSystemPackage(string packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return true;
            if (packageId.Contains("ValheimPanelBridge", StringComparison.OrdinalIgnoreCase)) return true;
            if (packageId.EndsWith("BepInExPack_Valheim", StringComparison.OrdinalIgnoreCase)) return true;
            if (packageId.EndsWith("BepInExPack", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string NormalizeSourceName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "Local";
            if (raw.Contains("hexium", StringComparison.OrdinalIgnoreCase)) return "Hexium";
            if (raw.Contains("thunder", StringComparison.OrdinalIgnoreCase)) return "Thunderstore";
            return raw.Trim();
        }

        private static string FormatModLine(ClientPackModEntry mod)
        {
            string ver = string.IsNullOrWhiteSpace(mod.Version) ? "" : $" v{mod.Version}";
            string src = string.IsNullOrWhiteSpace(mod.Source) ? "" : $" [{mod.Source}]";
            return $"- {mod.DisplayName}{ver}{src}";
        }

        private static string? QueryProfileModsJson(string dbPath, string profileDir)
        {
            try
            {
                return QueryProfileModsInternal(dbPath, profileDir, SQLITE_OPEN_READONLY);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex, "резервное копирование Gale SQLite");
                string tempDir = Path.Combine(Path.GetTempPath(), "valheim_panel_export_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    string tempDb = Path.Combine(tempDir, "data.sqlite3");
                    CopyShared(dbPath, tempDb);
                    foreach (string suf in new[] { "-wal", "-shm" })
                    {
                        string sc = dbPath + suf;
                        if (File.Exists(sc))
                        {
                            try { CopyShared(sc, tempDb + suf); } catch (Exception copyEx) { PanelDiagLog.Warn("ClientPackExporter", copyEx); }
                        }
                    }
                    return QueryProfileModsInternal(tempDb, profileDir, SQLITE_OPEN_READWRITE);
                }
                finally
                {
                    try { Directory.Delete(tempDir, true); } catch (Exception cleanupEx) { PanelDiagLog.Warn("ClientPackExporter", cleanupEx); }
                }
            }
        }

        private static string? QueryProfileModsInternal(string dbPath, string profileDir, int flags)
        {
            string targetNorm = NormalizePathKey(profileDir);
            string targetLeaf = Path.GetFileName(profileDir.TrimEnd('\\', '/'));
            string? fallbackByLeaf = null;

            byte[] pathBytes = Encoding.UTF8.GetBytes(dbPath + "\0");
            int rc = sqlite3_open_v2(pathBytes, out IntPtr db, flags, IntPtr.Zero);
            if (rc != SQLITE_OK)
            {
                if (db != IntPtr.Zero) sqlite3_close(db);
                throw new IOException("sqlite3_open_v2 error " + rc);
            }

            try
            {
                sqlite3_busy_timeout(db, 3000);
                byte[] sql = Encoding.UTF8.GetBytes("SELECT id, name, path, game_slug, mods FROM profiles WHERE lower(game_slug) = 'valheim'\0");
                rc = sqlite3_prepare_v2(db, sql, -1, out IntPtr stmt, IntPtr.Zero);
                if (rc != SQLITE_OK) throw new IOException("sqlite3_prepare_v2 error " + rc);
                try
                {
                    while (sqlite3_step(stmt) == SQLITE_ROW)
                    {
                        string name = ReadCol(stmt, 1);
                        string path = ReadCol(stmt, 2);
                        string mods = ReadCol(stmt, 4);

                        if (!string.IsNullOrEmpty(targetNorm) && NormalizePathKey(path) == targetNorm)
                            return mods;

                        if (fallbackByLeaf == null && !string.IsNullOrEmpty(targetLeaf) &&
                            string.Equals(name, targetLeaf, StringComparison.OrdinalIgnoreCase))
                        {
                            fallbackByLeaf = mods;
                        }
                    }
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
            finally
            {
                sqlite3_close(db);
            }

            return fallbackByLeaf;
        }

        private static string ReadCol(IntPtr stmt, int idx)
        {
            if (sqlite3_column_type(stmt, idx) == 5) return "";
            IntPtr ptr = sqlite3_column_text(stmt, idx);
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private static void CopyShared(string src, string dst)
        {
            using var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
            inFs.CopyTo(outFs, 65536);
        }

        private static string NormalizePathKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant(); }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ClientPackExporter", ex);
                return path.Trim().TrimEnd('\\', '/').ToLowerInvariant();
            }
        }

        private static string MakeSafeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name.Trim())
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c);
            string res = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(res) ? "Valheim" : res;
        }

        private static bool IsApipa(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 169 && b[1] == 254;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0):0.00} МБ";
            return $"{Math.Max(1, bytes / 1024)} КБ";
        }
    }
}
