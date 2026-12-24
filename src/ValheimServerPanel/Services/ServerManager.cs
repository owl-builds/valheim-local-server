using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    public readonly record struct ProcessSnapshot(
        bool IsRunning,
        int Pid,
        double RamMb,
        double RamGb,
        double CpuPercent,
        int AllocatedThreads,
        TimeSpan Uptime,
        bool UnexpectedCrash);

    /// <summary>
    /// Менеджер конфигурации, жизненного цикла valheim_server.exe, синхронизации модов, бэкапов,
    /// автонаблюдения за Gale и списков доступа.
    /// </summary>
    public sealed class ServerManager : IDisposable
    {
        private static readonly JsonSerializerOptions JsonReadOpts = new() { PropertyNameCaseInsensitive = true };
        private static readonly JsonSerializerOptions JsonWriteOpts = new() { WriteIndented = true };

        private static readonly Regex RxSteamConn = new(@"Got connection SteamID\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxCharZdoid = new(@"Got character ZDOID from\s+(.+?)\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxLogTime = new(@"^(\d{2}/\d{2}/\d{4}\s+\d{2}:\d{2}:\d{2}):", RegexOptions.Compiled);

        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly Dictionary<string, RecentPlayerEntry> _sessionSeenPlayers = new(StringComparer.OrdinalIgnoreCase);

        // Замер CPU% процесса через дельту TotalProcessorTime между тиками
        private int _lastCpuPid;
        private TimeSpan _lastTotalProcessorTime;
        private DateTime _lastCpuSampleUtc;

        private int _activeBackupOps;
        private int _activeSaveOps;

        // Наблюдатель изменений в Gale (FileSystemWatcher + debounce 2.5 c)
        private FileSystemWatcher? _galeProfileWatcher;
        private FileSystemWatcher? _galeDbWatcher;
        private Timer? _galeDebounceTimer;
        private bool _pendingGaleSync;

        public string ToolsRoot { get; }
        public string ConfigPath => Path.Combine(ToolsRoot, "server_config.json");
        public string SyncScriptPath => Path.Combine(ToolsRoot, "sync_mods.ps1");
        public string BackupScriptPath => Path.Combine(ToolsRoot, "backup_world.ps1");
        public string ServerBepInExDir => Path.Combine(ToolsRoot, "server_bepinex");
        public string ServerConfigDir => Path.Combine(ServerBepInExDir, "config");
        public string LogsDir => Path.Combine(ToolsRoot, "logs");
        public string BackupsDir => Path.Combine(ToolsRoot, "backups");
        public string ServerLogPath => Path.Combine(LogsDir, "server_latest.log");
        public string BepInExLogPath => Path.Combine(ServerBepInExDir, "LogOutput.log");
        public string LastSyncLogPath => Path.Combine(LogsDir, "last_sync.log");
        public string LastSyncJsonPath => Path.Combine(LogsDir, "last_sync_report.json");
        public string ValheimDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow\IronGate\Valheim");
        public string WorldsLocalDir => Path.Combine(ValheimDataDir, "worlds_local");

        public ServerConfig Config { get; private set; }
        public BridgeClient Bridge { get; }
        public NetworkService Network { get; }
        public HostFortressService HostFortress { get; } = new();

        public ServerStateKind State { get; private set; } = ServerStateKind.Stopped;
        public int CurrentPid { get; private set; }
        public bool LaunchedByPanel { get; private set; }
        public DateTime? ProcessStartTime { get; private set; }
        public bool UserRequestedStop { get; private set; }
        public bool IsBackupRunning => Volatile.Read(ref _activeBackupOps) > 0;
        public bool IsManualSaveRunning => Volatile.Read(ref _activeSaveOps) > 0;
        public bool IsBusyTransition => State is ServerStateKind.SyncingMods or ServerStateKind.BackingUp or ServerStateKind.Stopping;
        public bool PendingGaleSync { get => _pendingGaleSync; set => _pendingGaleSync = value; }

        public event Action<string>? StatusMessage;
        public event Action? GaleProfileChanged;

        public ServerManager(bool skipConfigSave = false)
        {
            ToolsRoot = ResolveToolsRoot();
            Directory.CreateDirectory(LogsDir);
            PanelDiagLog.Initialize(LogsDir);
            Directory.CreateDirectory(BackupsDir);
            EnsureBridgeDeployed();
            Config = LoadConfig();
            EnsureInitialPathsDetected(saveIfMissing: !skipConfigSave);
            Bridge = new BridgeClient(ToolsRoot);
            Network = new NetworkService();
        }

        /// <summary>
        /// Чистая проверяемая формула гарда выхода: выход разрешён ТОЛЬКО если процесс valheim_server.exe не запущен,
        /// менеджер полностью в состоянии Stopped и не выполняется сохранение мира или бэкап.
        /// </summary>
        public static bool CanExitSafely(
            bool serverProcessRunning,
            ServerStateKind state,
            bool isSavingWorld,
            bool isBackupInProgress)
        {
            return !serverProcessRunning
                && state == ServerStateKind.Stopped
                && !isSavingWorld
                && !isBackupInProgress;
        }

        public bool EvaluateCanExitNow(BridgeStatusResponse? lastBridgeStatus, out string blockReason)
        {
            bool procRunning = false;
            try { procRunning = Process.GetProcessesByName("valheim_server").Length > 0; }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "проверка процесса при выходе"); }

            bool saving = IsManualSaveRunning || (lastBridgeStatus?.Ok == true && lastBridgeStatus.IsSaving);
            bool backingUp = IsBackupRunning || State == ServerStateKind.BackingUp;

            if (CanExitSafely(procRunning, State, saving, backingUp))
            {
                blockReason = "";
                return true;
            }

            if (saving)
                blockReason = "Прямо сейчас выполняется сохранение мира.";
            else if (backingUp)
                blockReason = "Прямо сейчас создаётся резервная копия мира.";
            else if (State == ServerStateKind.Stopping)
                blockReason = "Выполняется штатная остановка сервера и сохранение мира.";
            else if (State == ServerStateKind.SyncingMods)
                blockReason = "Выполняется синхронизация модов из Gale.";
            else if (procRunning)
                blockReason = LaunchedByPanel
                    ? "Сервер Valheim запущен из панели и продолжает работу."
                    : "Обнаружен работающий процесс valheim_server.exe.";
            else
                blockReason = "Активна фоновая операция управления сервером.";

            return false;
        }

        private static string ResolveToolsRoot()
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (File.Exists(Path.Combine(baseDir, "sync_mods.ps1")) || File.Exists(Path.Combine(baseDir, "server_config.json")))
                return baseDir;

            string? dir = baseDir;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "sync_mods.ps1")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }

            return baseDir;
        }

        public ServerConfig LoadConfig()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<ServerConfig>(json, JsonReadOpts);
                    if (cfg != null)
                    {
                        NormalizeLoadedConfig(cfg);
                        Config = cfg;
                        return cfg;
                    }
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение server_config.json"); }

            // Если server_config.json отсутствует, загружаем базовый шаблон server_config.template.json
            string[] templateCandidates =
            {
                Path.Combine(ToolsRoot, "server_config.template.json"),
                Path.Combine(AppContext.BaseDirectory.TrimEnd('\\', '/'), "server_config.template.json")
            };
            foreach (string tplPath in templateCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!File.Exists(tplPath))
                        continue;
                    string tplJson = File.ReadAllText(tplPath, Encoding.UTF8);
                    var tplCfg = JsonSerializer.Deserialize<ServerConfig>(tplJson, JsonReadOpts);
                    if (tplCfg != null)
                    {
                        if (!string.IsNullOrWhiteSpace(tplCfg.GaleProfileDir) && tplCfg.GaleProfileDir.Contains('%'))
                        {
                            string expanded = Environment.ExpandEnvironmentVariables(tplCfg.GaleProfileDir);
                            tplCfg.GaleProfileDir = Directory.Exists(expanded) ? expanded : "";
                        }
                        ApplyFirstRunDefaults(tplCfg);
                        NormalizeLoadedConfig(tplCfg);
                        Config = tplCfg;
                        return tplCfg;
                    }
                }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение server_config.template.json"); }
            }

            var fallbackCfg = new ServerConfig();
            ApplyFirstRunDefaults(fallbackCfg);
            NormalizeLoadedConfig(fallbackCfg);
            Config = fallbackCfg;
            return Config;
        }

        private void ApplyFirstRunDefaults(ServerConfig cfg)
        {
            if (string.IsNullOrWhiteSpace(cfg.ServerName) ||
                string.Equals(cfg.ServerName, "MyValheimServer", StringComparison.OrdinalIgnoreCase))
            {
                cfg.ServerName = "Наш сервер Valheim";
            }

            if (string.IsNullOrWhiteSpace(cfg.WorldName) ||
                string.Equals(cfg.WorldName, "MyWorld", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cfg.WorldName, "TestWorld", StringComparison.OrdinalIgnoreCase))
            {
                cfg.WorldName = DetectDefaultWorldName();
            }
        }

        /// <summary>
        /// Автоматически подбирает первый реальный мир из %USERPROFILE%\AppData\LocalLow\IronGate\Valheim\worlds_local
        /// (исключая автобэкапы и TestWorld). Если реальных миров нет, возвращает нейтральное "MyWorld".
        /// </summary>
        public string DetectDefaultWorldName()
        {
            try
            {
                if (Directory.Exists(WorldsLocalDir))
                {
                    var found = new List<string>();

                    // Формат Valheim 1.0: подпапка с файлами мира (_main.*, .fwl, .db)
                    foreach (string dir in Directory.EnumerateDirectories(WorldsLocalDir))
                    {
                        string name = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(name) ||
                            name.Contains("_backup_", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "TestWorld", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        bool hasWorldFiles = Directory.EnumerateFiles(dir).Any(f =>
                        {
                            string fn = Path.GetFileName(f);
                            return fn.StartsWith("_main.", StringComparison.OrdinalIgnoreCase) ||
                                   fn.EndsWith(".fwl", StringComparison.OrdinalIgnoreCase) ||
                                   fn.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
                        });
                        if (hasWorldFiles)
                            found.Add(name);
                    }

                    // Legacy-формат: .fwl прямо в worlds_local
                    foreach (string file in Directory.EnumerateFiles(WorldsLocalDir, "*.fwl"))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrWhiteSpace(name) ||
                            name.Contains("_backup_", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "TestWorld", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        found.Add(name);
                    }

                    string? best = found
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();

                    if (!string.IsNullOrWhiteSpace(best))
                        return best;
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ServerManager", ex, "автопоиск мира в worlds_local");
            }

            return "MyWorld";
        }

        /// <summary>
        /// Автоматически разворачивает встроенный служебный модуль ValheimPanelBridge.dll
        /// в server_bepinex\plugins\_ValheimPanelBridge\, если рядом с панелью лежит эталонная DLL.
        /// </summary>
        public bool EnsureBridgeDeployed() => TryEnsureBridgeDeployed(ToolsRoot, ServerBepInExDir);

        public static bool TryEnsureBridgeDeployed(string toolsRoot, string serverBepInExDir)
        {
            if (string.IsNullOrWhiteSpace(serverBepInExDir))
                return false;

            string targetDll = Path.Combine(serverBepInExDir, @"plugins\_ValheimPanelBridge\ValheimPanelBridge.dll");
            if (File.Exists(targetDll))
                return true;

            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            var candidates = new[]
            {
                string.IsNullOrWhiteSpace(toolsRoot) ? "" : Path.Combine(toolsRoot, "ValheimPanelBridge.dll"),
                string.IsNullOrWhiteSpace(toolsRoot) ? "" : Path.Combine(toolsRoot, @"bridge\ValheimPanelBridge.dll"),
                string.IsNullOrWhiteSpace(toolsRoot) ? "" : Path.Combine(toolsRoot, @"_ValheimPanelBridge\ValheimPanelBridge.dll"),
                Path.Combine(baseDir, "ValheimPanelBridge.dll"),
                Path.Combine(baseDir, @"bridge\ValheimPanelBridge.dll"),
                Path.Combine(baseDir, @"_ValheimPanelBridge\ValheimPanelBridge.dll")
            };

            foreach (string src in candidates.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!File.Exists(src))
                        continue;

                    string? targetDir = Path.GetDirectoryName(targetDll);
                    if (!string.IsNullOrWhiteSpace(targetDir))
                        Directory.CreateDirectory(targetDir);

                    File.Copy(src, targetDll, overwrite: false);
                    PanelDiagLog.Info("BridgeDeploy", $"Автоустановка служебного модуля: {src} -> {targetDll}");
                    return File.Exists(targetDll);
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("BridgeDeploy", ex, $"автоустановка ValheimPanelBridge.dll из {src}");
                }
            }

            return File.Exists(targetDll);
        }

        private static void NormalizeLoadedConfig(ServerConfig cfg)
        {
            if (cfg.ForceClientOnlyMods == null) cfg.ForceClientOnlyMods = new List<string>();
            if (cfg.RamBudgetGb < 2.0) cfg.RamBudgetGb = 6.0;
            if (cfg.SaveIntervalMinutes <= 0) cfg.SaveIntervalMinutes = 30;
            if (cfg.MinPlayersForRaids < 0) cfg.MinPlayersForRaids = 2;
            if (string.IsNullOrWhiteSpace(cfg.CpuThreadMode)) cfg.CpuThreadMode = "auto";
            if (string.IsNullOrWhiteSpace(cfg.ProcessPriority)) cfg.ProcessPriority = "AboveNormal";
        }

        public void SaveConfig(ServerConfig cfg)
        {
            Config = cfg;
            string json = JsonSerializer.Serialize(cfg, JsonWriteOpts);
            File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));
        }

        /// <summary>
        /// Однократный автопоиск ServerDir и GaleProfileDir при старте: если поля пустые или пути не существуют,
        /// панель сама находит их и сохраняет в server_config.json (если saveIfMissing истинно).
        /// Если server_config.json ещё не создан на чистом ПК, файл создаётся один раз из шаблона.
        /// </summary>
        public void EnsureInitialPathsDetected(bool saveIfMissing = true)
        {
            bool configFileMissing = !File.Exists(ConfigPath);
            bool changed = false;

            if (string.IsNullOrWhiteSpace(Config.ServerDir) || !File.Exists(Path.Combine(Config.ServerDir, "valheim_server.exe")))
            {
                string? detectedServer = DetectSteamServerDir(ignoreConfigured: true);
                if (!string.IsNullOrWhiteSpace(detectedServer))
                {
                    Config.ServerDir = detectedServer;
                    changed = true;
                }
            }

            if (string.IsNullOrWhiteSpace(Config.GaleProfileDir) || !Directory.Exists(Config.GaleProfileDir))
            {
                string? detectedGale = GaleProfileService.DetectDefaultGaleProfileDir();
                if (!string.IsNullOrWhiteSpace(detectedGale))
                {
                    Config.GaleProfileDir = detectedGale;
                    changed = true;
                }
            }

            if (saveIfMissing && (changed || configFileMissing))
            {
                try { SaveConfig(Config); }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "автосохранение найденных путей"); }
            }
        }

        public string? DetectSteamServerDir(bool ignoreConfigured = false)
        {
            if (!ignoreConfigured && !string.IsNullOrWhiteSpace(Config.ServerDir) &&
                File.Exists(Path.Combine(Config.ServerDir, "valheim_server.exe")))
            {
                return Config.ServerDir;
            }

            var candidates = new List<string>();
            string? steamDir =
                Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string ??
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string ??
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string;

            if (!string.IsNullOrWhiteSpace(steamDir))
            {
                steamDir = steamDir.Replace('/', '\\').TrimEnd('\\');
                candidates.Add(Path.Combine(steamDir, @"steamapps\common\Valheim dedicated server"));

                string vdfPath = Path.Combine(steamDir, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    try
                    {
                        foreach (string line in File.ReadLines(vdfPath, Encoding.UTF8))
                        {
                            var m = Regex.Match(line, "\"path\"\\s+\"([^\"]+)\"");
                            if (!m.Success) continue;
                            string lib = m.Groups[1].Value.Replace(@"\\", @"\").TrimEnd('\\');
                            candidates.Add(Path.Combine(lib, @"steamapps\common\Valheim dedicated server"));
                        }
                    }
                    catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение libraryfolders.vdf"); }
                }
            }

            // Типовые диски и пути Steam как резерв
            foreach (string drive in new[] { "C:", "D:", "E:", "F:" })
            {
                candidates.Add(drive + @"\Program Files (x86)\Steam\steamapps\common\Valheim dedicated server");
                candidates.Add(drive + @"\SteamLibrary\steamapps\common\Valheim dedicated server");
                candidates.Add(drive + @"\Games\Steam\steamapps\common\Valheim dedicated server");
                candidates.Add(drive + @"\Steam\steamapps\common\Valheim dedicated server");
            }

            foreach (string c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(Path.Combine(c, "valheim_server.exe")))
                        return Path.GetFullPath(c).TrimEnd('\\');
                }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "проверка каталога сервера"); }
            }

            return null;
        }

        public List<string> DiscoverLocalWorlds()
        {
            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(WorldsLocalDir)) return new List<string>();

            try
            {
                foreach (string dir in Directory.GetDirectories(WorldsLocalDir))
                {
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Contains("_backup_", StringComparison.OrdinalIgnoreCase)) continue;
                    bool hasV1 = Directory.EnumerateFiles(dir, "*.fwl2", SearchOption.TopDirectoryOnly).Any()
                              || Directory.EnumerateFiles(dir, "*.db2", SearchOption.TopDirectoryOnly).Any();
                    if (hasV1) set.Add(name);
                }

                foreach (string fwl in Directory.GetFiles(WorldsLocalDir, "*.fwl", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileNameWithoutExtension(fwl);
                    if (!string.IsNullOrWhiteSpace(name) && !name.Contains("_backup_", StringComparison.OrdinalIgnoreCase))
                        set.Add(name);
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "поиск локальных миров"); }

            return set.ToList();
        }

        public static double GetTotalSystemRamGb()
        {
            try
            {
                long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
                if (total > 0) return Math.Round(total / (1024.0 * 1024.0 * 1024.0), 1);
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение объёма ОЗУ"); }
            return 16.0;
        }

        public int GetConfiguredCpuThreads()
        {
            int total = Math.Max(1, Environment.ProcessorCount);
            string mode = (Config.CpuThreadMode ?? "auto").Trim().ToLowerInvariant();
            if (mode == "reserve2") return Math.Max(2, total - 2);
            if (mode == "custom" && Config.CpuThreads >= 2) return Math.Clamp(Config.CpuThreads, 2, total);
            return total;
        }

        public static IntPtr BuildAffinityMask(int targetThreads)
        {
            int total = Math.Clamp(Environment.ProcessorCount, 1, 63);
            int count = Math.Clamp(targetThreads, 1, total);
            long mask = (1L << count) - 1L;
            return new IntPtr(mask);
        }

        /// <summary>
        /// Проверяет живой процесс valheim_server.exe и измеряет ресурсы СТРОГО этого процесса по PID.
        /// </summary>
        public ProcessSnapshot RefreshProcessSnapshot()
        {
            Process? target = null;
            try
            {
                var procs = Process.GetProcessesByName("valheim_server");
                if (procs.Length > 0)
                {
                    target = procs.FirstOrDefault(p => p.Id == CurrentPid) ?? procs[0];
                    foreach (var p in procs)
                    {
                        if (!ReferenceEquals(p, target)) p.Dispose();
                    }
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "поиск процесса valheim_server"); }

            if (target != null)
            {
                using (target)
                {
                    if (CurrentPid != target.Id)
                    {
                        bool wasLaunchedHere = LaunchedByPanel && CurrentPid == target.Id;
                        CurrentPid = target.Id;
                        if (!wasLaunchedHere && State == ServerStateKind.Stopped)
                        {
                            LaunchedByPanel = false;
                            State = ServerStateKind.Starting;
                        }
                        try { ProcessStartTime = target.StartTime; }
                        catch (Exception ex)
                        {
                            PanelDiagLog.Warn("ServerManager", ex, "чтение StartTime процесса");
                            ProcessStartTime = DateTime.Now;
                        }
                    }

                    double ramMb = 0;
                    double ramGb = 0;
                    try
                    {
                        long ws = target.WorkingSet64;
                        ramMb = Math.Round(ws / (1024.0 * 1024.0), 1);
                        ramGb = Math.Round(ws / (1024.0 * 1024.0 * 1024.0), 2);
                    }
                    catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение WorkingSet процесса"); }

                    int allocatedThreads = GetProcessAllocatedThreads(target);
                    double cpuPercent = SampleCpuPercent(target, allocatedThreads);

                    TimeSpan uptime = ProcessStartTime.HasValue ? (DateTime.Now - ProcessStartTime.Value) : TimeSpan.Zero;
                    if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;

                    return new ProcessSnapshot(true, CurrentPid, ramMb, ramGb, cpuPercent, allocatedThreads, uptime, false);
                }
            }

            bool crashed = false;
            if (CurrentPid != 0)
            {
                if (LaunchedByPanel && !UserRequestedStop && Config.AutoRestart && State is ServerStateKind.Starting or ServerStateKind.Online)
                {
                    crashed = true;
                }
                CurrentPid = 0;
                LaunchedByPanel = false;
                ProcessStartTime = null;
                ResetCpuSampler();
                if (!IsBusyTransition)
                {
                    State = ServerStateKind.Stopped;
                }
            }

            return new ProcessSnapshot(false, 0, 0, 0, 0, GetConfiguredCpuThreads(), TimeSpan.Zero, crashed);
        }

        private int GetProcessAllocatedThreads(Process proc)
        {
            try
            {
                ulong mask = (ulong)proc.ProcessorAffinity.ToInt64();
                int count = BitOperations.PopCount(mask);
                if (count > 0 && count <= Environment.ProcessorCount)
                    return count;
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение ProcessorAffinity"); }
            return GetConfiguredCpuThreads();
        }

        private double SampleCpuPercent(Process proc, int allocatedThreads)
        {
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                TimeSpan totalCpu = proc.TotalProcessorTime;

                if (_lastCpuPid != proc.Id || _lastCpuSampleUtc == DateTime.MinValue)
                {
                    _lastCpuPid = proc.Id;
                    _lastTotalProcessorTime = totalCpu;
                    _lastCpuSampleUtc = nowUtc;
                    return 0.0;
                }

                double wallMs = (nowUtc - _lastCpuSampleUtc).TotalMilliseconds;
                double cpuMs = (totalCpu - _lastTotalProcessorTime).TotalMilliseconds;

                _lastTotalProcessorTime = totalCpu;
                _lastCpuSampleUtc = nowUtc;

                if (wallMs < 100.0) return 0.0;
                double pct = (cpuMs / (wallMs * Math.Max(1, allocatedThreads))) * 100.0;
                return Math.Clamp(Math.Round(pct, 1), 0.0, 100.0);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ServerManager", ex, "расчёт загрузки ЦП");
                return 0.0;
            }
        }

        private void ResetCpuSampler()
        {
            _lastCpuPid = 0;
            _lastTotalProcessorTime = TimeSpan.Zero;
            _lastCpuSampleUtc = DateTime.MinValue;
        }

        public void UpdateStateFromBridge(BridgeStatusResponse? status, bool processRunning)
        {
            if (IsBusyTransition) return;

            if (!processRunning)
            {
                if (HostFortress.IsSleepBlockActive)
                    HostFortress.ReleaseSleepBlock();
                State = ServerStateKind.Stopped;
                return;
            }

            if (status != null && status.Ok)
            {
                State = status.State switch
                {
                    "online" => ServerStateKind.Online,
                    "stopping" => ServerStateKind.Stopping,
                    _ => ServerStateKind.Starting
                };

                foreach (var p in status.Players)
                {
                    if (!string.IsNullOrWhiteSpace(p.HostName))
                    {
                        _sessionSeenPlayers[p.HostName] = new RecentPlayerEntry
                        {
                            Name = string.IsNullOrWhiteSpace(p.Name) ? "Неизвестно" : p.Name,
                            SteamId = p.HostName,
                            LastSeen = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                            Note = "Онлайн в текущей сессии"
                        };
                    }
                }
            }
            else
            {
                State = ServerStateKind.Starting;
            }
        }

        public async Task<BridgeSaveResponse> SaveWorldTrackedAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _activeSaveOps);
            try
            {
                return await Bridge.SaveWorldAsync(force: false, ct: ct);
            }
            finally
            {
                Interlocked.Decrement(ref _activeSaveOps);
            }
        }

        public string BuildServerLaunchFlags()
        {
            var parts = new List<string>();
            if (Config.SaveIntervalMinutes > 0)
            {
                parts.Add($"-saveinterval {Config.SaveIntervalMinutes * 60}");
            }
            if (!string.IsNullOrWhiteSpace(Config.WorldPreset))
            {
                parts.Add($"-preset {Config.WorldPreset.Trim()}");
            }

            void AddMod(string key, string? val)
            {
                if (!string.IsNullOrWhiteSpace(val))
                    parts.Add($"-modifier {key} {val.Trim()}");
            }
            AddMod("combat", Config.ModifierCombat);
            AddMod("deathpenalty", Config.ModifierDeathPenalty);
            AddMod("resources", Config.ModifierResources);
            AddMod("raids", Config.ModifierRaids);
            AddMod("portals", Config.ModifierPortals);

            int total = Math.Max(1, Environment.ProcessorCount);
            int targetThreads = GetConfiguredCpuThreads();
            if (targetThreads >= 2 && targetThreads < total)
            {
                parts.Add($"-job-worker-count {targetThreads}");
            }

            return string.Join(" ", parts);
        }

        public async Task<(bool Ok, string Message)> StartServerAsync(bool skipPreStartBackup = false)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (Process.GetProcessesByName("valheim_server").Length > 0)
                    return (false, "Сервер valheim_server.exe уже запущен.");

                string? serverDir = DetectSteamServerDir();
                if (string.IsNullOrEmpty(serverDir))
                    return (false, "Не удалось найти Valheim dedicated server. Укажите путь в разделе \"Настройки\".");

                UserRequestedStop = false;

                // 1. Бэкап перед стартом (если включён и мир уже существует)
                if (!skipPreStartBackup && Config.BackupOnStart && File.Exists(BackupScriptPath))
                {
                    State = ServerStateKind.BackingUp;
                    StatusMessage?.Invoke("Создание резервной копии перед запуском...");
                    var bk = await RunBackupScriptAsync("Backup", tag: "prestart", skipLiveSave: true);
                    if (!bk.Ok)
                    {
                        StatusMessage?.Invoke($"Пропуск резервной копии перед стартом: {bk.Output}");
                    }
                }

                // 2. Синхронизация модов из Gale (перед запуском сервера всегда актуализируем)
                if (File.Exists(SyncScriptPath) && !string.IsNullOrWhiteSpace(Config.GaleProfileDir) && Directory.Exists(Config.GaleProfileDir))
                {
                    State = ServerStateKind.SyncingMods;
                    StatusMessage?.Invoke("Синхронизация модов с Gale...");
                    var syncRes = await RunSyncModsInternalAsync();
                    if (!syncRes.Ok)
                    {
                        State = ServerStateKind.Stopped;
                        return (false, "Ошибка синхронизации модов: " + syncRes.Output);
                    }
                    _pendingGaleSync = false;
                }

                EnsureBridgeDeployed();

                string preloaderDll = Path.Combine(ServerBepInExDir, @"core\BepInEx.Preloader.dll");
                if (!File.Exists(preloaderDll))
                {
                    State = ServerStateKind.Stopped;
                    return (false, $"Не найден BepInEx.Preloader.dll: {preloaderDll}");
                }

                // 3. Проверка winhttp.dll и doorstop_config.ini
                EnsureDoorstopFiles(serverDir);
                (string enableFlag, string targetFlag) = DetectDoorstopFlags(serverDir);

                // 4. Формирование аргументов (строго без -crossplay по умолчанию)
                string args =
                    $"-nographics -batchmode -console " +
                    $"-name \"{Config.ServerName}\" " +
                    $"-port {Config.Port} " +
                    $"-world \"{Config.WorldName}\" " +
                    $"-password \"{Config.Password}\" " +
                    $"-public {Config.Public} " +
                    $"-logFile \"{ServerLogPath}\"";

                string structuredFlags = BuildServerLaunchFlags();
                if (!string.IsNullOrWhiteSpace(structuredFlags))
                    args += " " + structuredFlags;

                if (!string.IsNullOrWhiteSpace(Config.ExtraArgs))
                    args += " " + Config.ExtraArgs.Trim();

                args += $" {enableFlag} true {targetFlag} \"{preloaderDll}\"";

                State = ServerStateKind.Starting;
                StatusMessage?.Invoke($"Запуск valheim_server.exe (мир: {Config.WorldName}, порт: {Config.Port})...");

                // Очищаем старые логи перед новым запуском процесса, чтобы читать строго текущую сессию
                try { File.WriteAllText(BepInExLogPath, string.Empty, new UTF8Encoding(false)); }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "очистка LogOutput.log"); }
                try { File.WriteAllText(ServerLogPath, string.Empty, new UTF8Encoding(false)); }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "очистка server_latest.log"); }

                string exePath = Path.Combine(serverDir, "valheim_server.exe");
                var env = new Dictionary<string, string> { ["SteamAppId"] = "892970" };
                int pid = NativeInterop.StartHiddenConsoleProcess(exePath, args, serverDir, env);

                ApplyProcessTuning(pid);
                HostFortress.EngageSleepBlock();

                CurrentPid = pid;
                LaunchedByPanel = true;
                ProcessStartTime = DateTime.Now;
                ResetCpuSampler();

                return (true, $"Сервер запущен (PID {pid}). Идёт загрузка мира...");
            }
            catch (Exception ex)
            {
                State = ServerStateKind.Stopped;
                return (false, "Ошибка запуска сервера: " + ex.Message);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private void ApplyProcessTuning(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                int targetThreads = GetConfiguredCpuThreads();
                if (targetThreads >= 2 && targetThreads < Environment.ProcessorCount)
                {
                    proc.ProcessorAffinity = BuildAffinityMask(targetThreads);
                }
                proc.PriorityClass = string.Equals(Config.ProcessPriority, "Normal", StringComparison.OrdinalIgnoreCase)
                    ? ProcessPriorityClass.Normal
                    : ProcessPriorityClass.AboveNormal;
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "применение приоритета и потоков ЦП"); }
        }

        public async Task<(bool Ok, string Message)> StopServerAsync(bool skipPostStopBackup = false)
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                var procs = Process.GetProcessesByName("valheim_server");
                if (procs.Length == 0)
                {
                    State = ServerStateKind.Stopped;
                    CurrentPid = 0;
                    LaunchedByPanel = false;
                    ResetCpuSampler();
                    return (true, "Сервер уже остановлен.");
                }

                UserRequestedStop = true;
                State = ServerStateKind.Stopping;

                // 1. Сначала принудительно сохраняем мир через ValheimPanelBridge (если онлайн)
                StatusMessage?.Invoke("Сохранение мира перед остановкой...");
                var saveRes = await SaveWorldTrackedAsync();
                if (saveRes.Ok)
                {
                    // Ожидаем фактического завершения сохранения, если движок ещё сбрасывает чанки
                    for (int i = 0; i < 20; i++)
                    {
                        var st = await Bridge.GetStatusAsync();
                        if (st == null || !st.IsSaving) break;
                        await Task.Delay(400);
                    }
                    StatusMessage?.Invoke($"Мир сохранён ({saveRes.DurationMs} мс). Штатная остановка...");
                }
                else
                {
                    StatusMessage?.Invoke("Отправка штатного сигнала остановки серверу...");
                }

                // 2. Посылаем штатный CTRL_C_EVENT каждому процессу valheim_server
                bool allExited = true;
                foreach (var proc in procs)
                {
                    using (proc)
                    {
                        int pid = proc.Id;
                        bool sent = await Task.Run(() => NativeInterop.SendCtrlCToProcess(pid));
                        if (!sent)
                        {
                            await RunPowerShellCtrlCFallbackAsync(pid);
                        }

                        bool exited = await Task.Run(() => proc.WaitForExit(30000));
                        if (!exited)
                        {
                            allExited = false;
                            try { proc.Kill(entireProcessTree: false); }
                            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "завершение процесса при остановке"); }
                        }
                    }
                }

                CurrentPid = 0;
                LaunchedByPanel = false;
                ProcessStartTime = null;
                ResetCpuSampler();
                HostFortress.ReleaseSleepBlock();

                // 3. Бэкап после остановки (если включён)
                if (!skipPostStopBackup && Config.BackupOnStop && File.Exists(BackupScriptPath))
                {
                    State = ServerStateKind.BackingUp;
                    StatusMessage?.Invoke("Создание резервной копии после остановки...");
                    await RunBackupScriptAsync("Backup", tag: "poststop", skipLiveSave: true);
                }

                State = ServerStateKind.Stopped;
                return allExited
                    ? (true, "Сервер штатно остановлен с сохранением мира.")
                    : (true, "Сервер остановлен принудительно по таймауту (30 с).");
            }
            catch (Exception ex)
            {
                State = ServerStateKind.Stopped;
                return (false, "Ошибка остановки: " + ex.Message);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task<(bool Ok, string Message)> ForceKillServerAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                UserRequestedStop = true;
                State = ServerStateKind.Stopping;
                var procs = Process.GetProcessesByName("valheim_server");
                int killed = 0;
                foreach (var proc in procs)
                {
                    using (proc)
                    {
                        try
                        {
                            proc.Kill(entireProcessTree: true);
                            await Task.Run(() => proc.WaitForExit(5000));
                            killed++;
                        }
                        catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "принудительное завершение процесса"); }
                    }
                }

                CurrentPid = 0;
                LaunchedByPanel = false;
                ProcessStartTime = null;
                ResetCpuSampler();
                HostFortress.ReleaseSleepBlock();
                State = ServerStateKind.Stopped;
                return (true, killed > 0
                    ? "Процесс сервера принудительно завершён без сохранения."
                    : "Процесс сервера уже не запущен.");
            }
            catch (Exception ex)
            {
                State = ServerStateKind.Stopped;
                return (false, "Ошибка принудительного завершения: " + ex.Message);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task<(bool Ok, string Message)> RestartServerAsync()
        {
            var stop = await StopServerAsync(skipPostStopBackup: true);
            if (!stop.Ok) return stop;
            await Task.Delay(1200);
            return await StartServerAsync(skipPreStartBackup: false);
        }

        public async Task<(bool Ok, string Output)> SyncModsNowAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (Process.GetProcessesByName("valheim_server").Length > 0)
                    return (false, "Остановите сервер перед синхронизацией модов.");

                if (string.IsNullOrWhiteSpace(Config.GaleProfileDir) || !Directory.Exists(Config.GaleProfileDir))
                    return (false, "Не задана или не существует папка профиля Gale.");

                State = ServerStateKind.SyncingMods;
                StatusMessage?.Invoke("Синхронизация модов из Gale...");
                var res = await RunSyncModsInternalAsync();
                if (res.Ok) _pendingGaleSync = false;
                State = ServerStateKind.Stopped;
                return res;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task<(bool Ok, string Output)> RunSyncModsInternalAsync()
        {
            string args = $"-NoProfile -ExecutionPolicy Bypass -File \"{SyncScriptPath}\" -ProfileDir \"{Config.GaleProfileDir}\" -TargetDir \"{ServerBepInExDir}\"";
            var (code, stdout, stderr) = await RunProcessCaptureAsync("powershell.exe", args, ToolsRoot);
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : (stdout + Environment.NewLine + stderr);
            return (code == 0, combined.Trim());
        }

        public void ConfigureGaleWatcher()
        {
            DisposeGaleWatcher();
            if (string.IsNullOrWhiteSpace(Config.GaleProfileDir) || !Directory.Exists(Config.GaleProfileDir))
                return;

            _galeDebounceTimer = new Timer(_ =>
            {
                _pendingGaleSync = true;
                GaleProfileChanged?.Invoke();
            }, null, Timeout.Infinite, Timeout.Infinite);

            void Schedule(object? s, FileSystemEventArgs e)
            {
                if (e.Name != null && e.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return;
                try { _galeDebounceTimer?.Change(2500, Timeout.Infinite); }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "перезапуск таймера GaleWatcher"); }
            }

            try
            {
                string bepDir = Path.Combine(Config.GaleProfileDir, "BepInEx");
                if (Directory.Exists(bepDir))
                {
                    _galeProfileWatcher = new FileSystemWatcher(bepDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                        EnableRaisingEvents = true
                    };
                    _galeProfileWatcher.Created += Schedule;
                    _galeProfileWatcher.Deleted += Schedule;
                    _galeProfileWatcher.Renamed += (s, e) => Schedule(s, e);
                }

                string? dbPath = GaleProfileService.FindGaleDatabasePath(Config.GaleProfileDir);
                if (!string.IsNullOrEmpty(dbPath))
                {
                    string dbDir = Path.GetDirectoryName(dbPath)!;
                    string dbFile = Path.GetFileName(dbPath);
                    _galeDbWatcher = new FileSystemWatcher(dbDir, dbFile)
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true
                    };
                    _galeDbWatcher.Changed += Schedule;
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "настройка GaleWatcher"); }
        }

        private void DisposeGaleWatcher()
        {
            try { _galeProfileWatcher?.Dispose(); } catch { }
            _galeProfileWatcher = null;
            try { _galeDbWatcher?.Dispose(); } catch { }
            _galeDbWatcher = null;
            try { _galeDebounceTimer?.Dispose(); } catch { }
            _galeDebounceTimer = null;
        }

        public async Task<(bool Ok, string Output)> RunBackupScriptAsync(string action, string tag = "manual", string? backupFile = null, bool skipLiveSave = false)
        {
            Interlocked.Increment(ref _activeBackupOps);
            try
            {
                var sb = new StringBuilder();
                sb.Append($"-NoProfile -ExecutionPolicy Bypass -File \"{BackupScriptPath}\" -Action {action} -WorldName \"{Config.WorldName}\" -MaxKeep {Config.BackupMaxKeep}");
                if (action == "Backup")
                {
                    sb.Append($" -Tag {tag}");
                    if (skipLiveSave) sb.Append(" -SkipLiveSave");
                }
                else if (action == "Restore" && !string.IsNullOrWhiteSpace(backupFile))
                {
                    sb.Append($" -BackupFile \"{backupFile}\"");
                }

                var (code, stdout, stderr) = await RunProcessCaptureAsync("powershell.exe", sb.ToString(), ToolsRoot);
                string text = string.IsNullOrWhiteSpace(stderr) ? stdout : (stdout + Environment.NewLine + stderr);
                return (code == 0, text.Trim());
            }
            finally
            {
                Interlocked.Decrement(ref _activeBackupOps);
            }
        }

        public async Task<(bool Ok, string Output)> RunBackupPinAsync(
            int? pinLatest = null,
            string? pinArchive = null,
            string? unpinArchive = null,
            string reason = "Manual")
        {
            Interlocked.Increment(ref _activeBackupOps);
            try
            {
                var sb = new StringBuilder();
                sb.Append($"-NoProfile -ExecutionPolicy Bypass -File \"{BackupScriptPath}\" -Action Pin -WorldName \"{Config.WorldName}\"");
                if (pinLatest.HasValue && pinLatest.Value > 0)
                {
                    sb.Append($" -PinLatest {pinLatest.Value} -Reason \"{reason.Replace("\"", "")}\"");
                }
                else if (!string.IsNullOrWhiteSpace(pinArchive))
                {
                    sb.Append($" -PinArchive \"{pinArchive}\" -Reason \"{reason.Replace("\"", "")}\"");
                }
                else if (!string.IsNullOrWhiteSpace(unpinArchive))
                {
                    sb.Append($" -UnpinArchive \"{unpinArchive}\"");
                }
                else
                {
                    return (false, "Не указана операция закрепления.");
                }

                var (code, stdout, stderr) = await RunProcessCaptureAsync("powershell.exe", sb.ToString(), ToolsRoot);
                string text = string.IsNullOrWhiteSpace(stderr) ? stdout : (stdout + Environment.NewLine + stderr);
                return (code == 0, text.Trim());
            }
            finally
            {
                Interlocked.Decrement(ref _activeBackupOps);
            }
        }

        private Dictionary<string, string> LoadPinnedBackupsMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string pinPath = Path.Combine(BackupsDir, "pinned_backups.json");
            if (!File.Exists(pinPath)) return map;

            try
            {
                string raw = File.ReadAllText(pinPath, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(raw)) return map;

                using var doc = JsonDocument.Parse(raw);
                void ReadEntry(JsonElement el)
                {
                    if (el.ValueKind != JsonValueKind.Object) return;
                    if (el.TryGetProperty("fileName", out var fnEl) && fnEl.ValueKind == JsonValueKind.String)
                    {
                        string fn = fnEl.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(fn))
                        {
                            string r = el.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                                ? rEl.GetString() ?? ""
                                : "";
                            map[fn] = r;
                        }
                    }
                }

                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                        ReadEntry(el);
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    ReadEntry(doc.RootElement);
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение карты закреплённых бэкапов"); }

            return map;
        }

        public List<BackupEntry> LoadBackups()
        {
            var list = new List<BackupEntry>();
            if (!Directory.Exists(BackupsDir)) return list;

            var pinnedMap = LoadPinnedBackupsMap();
            var rx = new Regex(@"^(?<world>.+)_(?<dt>\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})_(?<tag>[a-zA-Z0-9-]+)$", RegexOptions.Compiled);
            foreach (var fi in new DirectoryInfo(BackupsDir).GetFiles("*.zip").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                string baseName = Path.GetFileNameWithoutExtension(fi.Name);
                string world = "";
                string tag = "manual";
                DateTime createdAt = fi.LastWriteTime;
                string dtText = createdAt.ToString("yyyy-MM-dd HH:mm:ss");

                var m = rx.Match(baseName);
                if (m.Success)
                {
                    world = m.Groups["world"].Value;
                    tag = m.Groups["tag"].Value.ToLowerInvariant();
                    if (DateTime.TryParseExact(m.Groups["dt"].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    {
                        createdAt = parsed;
                        dtText = parsed.ToString("yyyy-MM-dd HH:mm:ss");
                    }
                }

                bool isPinned = pinnedMap.TryGetValue(fi.Name, out string? pinReason);
                list.Add(new BackupEntry
                {
                    FileName = fi.Name,
                    FullPath = fi.FullName,
                    WorldName = world,
                    Tag = tag,
                    CreatedLocal = dtText,
                    CreatedAt = createdAt,
                    SizeBytes = fi.Length,
                    SizeMB = Math.Round(fi.Length / (1024.0 * 1024.0), 3),
                    IsPinned = isPinned,
                    PinReason = isPinned ? (pinReason ?? "") : ""
                });
            }

            return list;
        }

        public static string FormatLastBackupLabel(List<BackupEntry> backups)
        {
            if (backups.Count == 0)
                return "Бэкапов пока нет";

            DateTime dt = backups[0].CreatedAt;
            DateTime today = DateTime.Today;
            if (dt.Date == today)
                return $"Последний: сегодня, {dt:HH:mm}";
            if (dt.Date == today.AddDays(-1))
                return $"Последний: вчера, {dt:HH:mm}";
            return $"Последний: {dt:dd.MM, HH:mm}";
        }

        public ModSyncReport? LoadModSyncReport()
        {
            try
            {
                if (File.Exists(LastSyncJsonPath))
                {
                    string json = File.ReadAllText(LastSyncJsonPath, Encoding.UTF8);
                    var rep = JsonSerializer.Deserialize<ModSyncReport>(json, JsonReadOpts);
                    if (rep != null)
                    {
                        // Совместимость со старым форматом отчёта до первого синка v2
                        if (rep.Mods.Count == 0 && (rep.CopiedLegacy?.Count > 0 || rep.SkippedLegacy?.Count > 0))
                        {
                            if (rep.CopiedLegacy != null)
                            {
                                foreach (var old in rep.CopiedLegacy)
                                {
                                    old.ServerAction = "Installed";
                                    old.Scope = "ServerAndClient";
                                    old.Source = old.BackendLegacy;
                                    rep.Mods.Add(old);
                                }
                            }
                            if (rep.SkippedLegacy != null)
                            {
                                foreach (var old in rep.SkippedLegacy)
                                {
                                    old.ServerAction = "SkippedClient";
                                    old.Scope = "ClientOnly";
                                    old.Source = old.BackendLegacy;
                                    rep.Mods.Add(old);
                                }
                            }
                        }

                        // Гарантированно скрываем внутренний мост из пользовательского списка
                        rep.Mods.RemoveAll(m => m.IsInternalBridge || string.Equals(m.PackageId, "_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase));
                        return rep;
                    }
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение last_sync_report.json"); }

            return new ModSyncReport
            {
                TimestampLocal = "Ещё не синхронизировано",
                ProfileDir = Config.GaleProfileDir,
                TargetDir = ServerBepInExDir,
                BridgePresent = File.Exists(Path.Combine(ServerBepInExDir, @"plugins\_ValheimPanelBridge\ValheimPanelBridge.dll"))
            };
        }

        public List<string> ReadAccessList(string fileName)
        {
            string path = Path.Combine(ValheimDataDir, fileName);
            var entries = new List<string>();
            if (!File.Exists(path)) return entries;

            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string trimmed = raw.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal))
                    continue;
                entries.Add(trimmed);
            }
            return entries;
        }

        public async Task SaveAccessListAsync(string fileName, IEnumerable<string> ids)
        {
            Directory.CreateDirectory(ValheimDataDir);
            string path = Path.Combine(ValheimDataDir, fileName);
            string header = fileName.ToLowerInvariant() switch
            {
                "adminlist.txt" => "// List admin players ID ONE per line",
                "bannedlist.txt" => "// List banned players ID ONE per line",
                "permittedlist.txt" => "// List permitted players ID ONE per line",
                _ => "// List player IDs ONE per line"
            };

            var clean = ids
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith("//", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var lines = new List<string> { header };
            lines.AddRange(clean);
            File.WriteAllLines(path, lines, new UTF8Encoding(false));

            await Bridge.ReloadAccessListsAsync();
        }

        public List<RecentPlayerEntry> LoadRecentPlayers()
        {
            var map = new Dictionary<string, RecentPlayerEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in _sessionSeenPlayers)
                map[kv.Key] = kv.Value;

            foreach (string logFile in new[] { ServerLogPath, BepInExLogPath })
            {
                if (!File.Exists(logFile)) continue;
                try
                {
                    using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8, true);
                    string? lastSteamId = null;
                    string lastTs = "";
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        var tm = RxLogTime.Match(line);
                        if (tm.Success) lastTs = tm.Groups[1].Value;

                        var mConn = RxSteamConn.Match(line);
                        if (mConn.Success)
                        {
                            lastSteamId = mConn.Groups[1].Value;
                            if (!map.ContainsKey(lastSteamId))
                            {
                                map[lastSteamId] = new RecentPlayerEntry
                                {
                                    Name = "Не определено",
                                    SteamId = lastSteamId,
                                    LastSeen = lastTs,
                                    Note = "Из лога подключения"
                                };
                            }
                            else if (!string.IsNullOrEmpty(lastTs))
                            {
                                map[lastSteamId].LastSeen = lastTs;
                            }
                            continue;
                        }

                        var mChar = RxCharZdoid.Match(line);
                        if (mChar.Success)
                        {
                            string pName = mChar.Groups[1].Value.Trim();
                            if (!string.IsNullOrEmpty(lastSteamId) && map.TryGetValue(lastSteamId, out var entry))
                            {
                                entry.Name = pName;
                                if (!string.IsNullOrEmpty(lastTs)) entry.LastSeen = lastTs;
                                entry.Note = "Сопоставлен по логу";
                            }
                            else
                            {
                                string key = "name:" + pName;
                                map[key] = new RecentPlayerEntry
                                {
                                    Name = pName,
                                    SteamId = "",
                                    LastSeen = lastTs,
                                    Note = "Имя из лога (ID не зафиксирован)"
                                };
                            }
                        }
                    }
                }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение списка недавних игроков"); }
            }

            return map.Values.OrderByDescending(x => x.LastSeen).ToList();
        }

        public List<PlayerJournalEntry> LoadUnifiedPlayers(BridgeStatusResponse? liveStatus, ZeroTierPeerRadarResult? radar = null)
        {
            var admins = new HashSet<string>(ReadAccessList("adminlist.txt"), StringComparer.OrdinalIgnoreCase);
            var banned = new HashSet<string>(ReadAccessList("bannedlist.txt"), StringComparer.OrdinalIgnoreCase);
            var permitted = new HashSet<string>(ReadAccessList("permittedlist.txt"), StringComparer.OrdinalIgnoreCase);

            var map = new Dictionary<string, PlayerJournalEntry>(StringComparer.OrdinalIgnoreCase);

            // 1. Онлайн-игроки из моста
            if (liveStatus?.Ok == true && liveStatus.Players != null)
            {
                foreach (var p in liveStatus.Players)
                {
                    string routeMode = ResolvePlayerRouteMode(p.Endpoint, radar);
                    if (!string.IsNullOrEmpty(routeMode))
                        p.RouteMode = routeMode;

                    string sid = p.HostName ?? "";
                    string key = !string.IsNullOrEmpty(sid) ? sid : ("name:" + (p.Name ?? ""));
                    map[key] = new PlayerJournalEntry
                    {
                        Name = string.IsNullOrWhiteSpace(p.Name) ? "Игрок" : p.Name,
                        SteamId = sid,
                        IsOnline = true,
                        Ping = p.Ping,
                        LastSeen = "В сети",
                        IsAdmin = p.IsAdmin || (!string.IsNullOrEmpty(sid) && admins.Contains(sid)),
                        IsBanned = !string.IsNullOrEmpty(sid) && banned.Contains(sid),
                        IsPermitted = !string.IsNullOrEmpty(sid) && permitted.Contains(sid),
                        RouteMode = p.RouteMode
                    };
                }
            }

            // 2. Недавние подключения из логов
            foreach (var r in LoadRecentPlayers())
            {
                string key = !string.IsNullOrEmpty(r.SteamId) ? r.SteamId : ("name:" + r.Name);
                if (map.ContainsKey(key)) continue;

                map[key] = new PlayerJournalEntry
                {
                    Name = string.IsNullOrWhiteSpace(r.Name) ? "Не определено" : r.Name,
                    SteamId = r.SteamId,
                    IsOnline = false,
                    Ping = -1,
                    LastSeen = r.LastSeen,
                    IsAdmin = !string.IsNullOrEmpty(r.SteamId) && admins.Contains(r.SteamId),
                    IsBanned = !string.IsNullOrEmpty(r.SteamId) && banned.Contains(r.SteamId),
                    IsPermitted = !string.IsNullOrEmpty(r.SteamId) && permitted.Contains(r.SteamId)
                };
            }

            return map.Values
                .OrderByDescending(x => x.IsOnline)
                .ThenByDescending(x => x.LastSeen)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public List<LogLineItem> CollectAllProblems()
        {
            var problems = new List<LogLineItem>();
            bool isRunning = RefreshProcessSnapshot().IsRunning;
            var syncRep = LoadModSyncReport();
            var sources = new (string Label, string FilePath)[]
            {
                ("Сервер", ServerLogPath),
                ("Загрузчик", BepInExLogPath),
                ("Синхронизация", LastSyncLogPath)
            };

            foreach (var (label, path) in sources)
            {
                if (!File.Exists(path)) continue;
                if ((label == "Сервер" || label == "Загрузчик") &&
                    DiagnosticsService.IsLogStaleRelativeToSync(path, syncRep, isRunning))
                {
                    continue;
                }
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8, true);
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        if (DiagnosticsService.IsNoisyHeadlessUnityError(line)) continue;

                        if (label == "Синхронизация")
                        {
                            if (line.TrimStart().StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
                                line.TrimStart().StartsWith("!", StringComparison.Ordinal))
                            {
                                var item = LogReaderService.ClassifyLine(line);
                                problems.Add(new LogLineItem
                                {
                                    Level = item.Level == "Info" ? "Warning" : item.Level,
                                    Source = label,
                                    Text = $"[{label}] {line}",
                                    Timestamp = $"[{label}] ",
                                    Tag = line.TrimStart().StartsWith("[ERROR]", StringComparison.OrdinalIgnoreCase) ? "[ОШИБКА] " : "[ПРЕДУПР.] ",
                                    Message = line.Trim(),
                                    TagBrush = item.TagBrush,
                                    MessageBrush = item.MessageBrush
                                });
                            }
                            continue;
                        }

                        var parsed = LogReaderService.ClassifyLine(line);
                        if (parsed.Level is "Error")
                        {
                            problems.Add(new LogLineItem
                            {
                                Level = "Error",
                                Source = label,
                                Text = $"[{label}] {line}",
                                Timestamp = string.IsNullOrEmpty(parsed.Timestamp) ? $"[{label}] " : $"{parsed.Timestamp}[{label}] ",
                                Tag = "[ОШИБКА] ",
                                Message = parsed.Message,
                                TagBrush = parsed.TagBrush,
                                MessageBrush = parsed.MessageBrush
                            });
                        }
                        else if (parsed.Level == "Warning" &&
                                 (parsed.Message.Contains("mismatch", StringComparison.OrdinalIgnoreCase) ||
                                  parsed.Message.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
                                  parsed.Message.Contains("Could not load", StringComparison.OrdinalIgnoreCase) ||
                                  parsed.Message.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                                  parsed.Message.Contains("Failed", StringComparison.OrdinalIgnoreCase)))
                        {
                            problems.Add(new LogLineItem
                            {
                                Level = "Warning",
                                Source = label,
                                Text = $"[{label}] {line}",
                                Timestamp = string.IsNullOrEmpty(parsed.Timestamp) ? $"[{label}] " : $"{parsed.Timestamp}[{label}] ",
                                Tag = "[ПРЕДУПР.] ",
                                Message = parsed.Message,
                                TagBrush = parsed.TagBrush,
                                MessageBrush = parsed.MessageBrush
                            });
                        }
                    }
                }
                catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "сбор проблем из LogOutput.log"); }
            }

            return problems;
        }

        private void EnsureDoorstopFiles(string serverDir)
        {
            foreach (string fname in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version" })
            {
                string dst = Path.Combine(serverDir, fname);
                string src = Path.Combine(Config.GaleProfileDir, fname);
                if (!File.Exists(dst) && File.Exists(src))
                {
                    File.Copy(src, dst, overwrite: true);
                }
            }
        }

        private (string EnableFlag, string TargetFlag) DetectDoorstopFlags(string serverDir)
        {
            string verFile = Path.Combine(serverDir, ".doorstop_version");
            if (!File.Exists(verFile)) verFile = Path.Combine(Config.GaleProfileDir, ".doorstop_version");
            if (File.Exists(verFile))
            {
                string ver = File.ReadAllText(verFile, Encoding.UTF8).Trim();
                if (ver.StartsWith("3.", StringComparison.Ordinal))
                    return ("--doorstop-enable", "--doorstop-target");
            }
            return ("--doorstop-enabled", "--doorstop-target-assembly");
        }

        private static async Task RunPowerShellCtrlCFallbackAsync(int pid)
        {
            string code =
                $"Add-Type -TypeDefinition 'using System.Runtime.InteropServices; public static class S {{ " +
                $"[DllImport(\"kernel32.dll\")] public static extern bool FreeConsole(); " +
                $"[DllImport(\"kernel32.dll\")] public static extern bool AttachConsole(uint p); " +
                $"[DllImport(\"kernel32.dll\")] public static extern bool SetConsoleCtrlHandler(System.IntPtr h, bool a); " +
                $"[DllImport(\"kernel32.dll\")] public static extern bool GenerateConsoleCtrlEvent(uint e, uint g); }}'; " +
                $"[S]::FreeConsole(); if ([S]::AttachConsole({pid})) {{ [S]::SetConsoleCtrlHandler([IntPtr]::Zero, $true); [S]::GenerateConsoleCtrlEvent(0, 0); Start-Sleep -Milliseconds 150; [S]::FreeConsole() }}";
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(code));
            await RunProcessCaptureAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {enc}", Environment.CurrentDirectory);
        }

        private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessCaptureAsync(string fileName, string arguments, string workDir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var p = new Process { StartInfo = psi };
            p.Start();
            Task<string> outTask = p.StandardOutput.ReadToEndAsync();
            Task<string> errTask = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode, await outTask, await errTask);
        }

        public static string ResolvePlayerRouteMode(string? endpoint, ZeroTierPeerRadarResult? radar)
        {
            if (radar == null || string.IsNullOrWhiteSpace(endpoint)) return "";
            string ep = endpoint.Trim();
            if (radar.RoutesByEndpoint.TryGetValue(ep, out var route) && !string.IsNullOrWhiteSpace(route.RouteMode))
                return route.RouteMode == "UNKNOWN" ? "" : route.RouteMode;

            int colon = ep.LastIndexOf(':');
            string ip = colon > 0 ? ep[..colon] : ep;
            if (radar.RoutesByIp.TryGetValue(ip, out var routeByIp) && !string.IsNullOrWhiteSpace(routeByIp.RouteMode))
                return routeByIp.RouteMode == "UNKNOWN" ? "" : routeByIp.RouteMode;

            return "";
        }

        public List<BridgeRescueCard> LoadRescueCardsFromDisk()
        {
            var result = new List<BridgeRescueCard>();
            string path = Path.Combine(LogsDir, "rescue_cards.jsonl");
            if (!File.Exists(path)) return result;

            try
            {
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                for (int i = lines.Length - 1; i >= 0 && result.Count < 20; i--)
                {
                    string ln = lines[i].Trim();
                    if (ln.Length == 0) continue;
                    try
                    {
                        var card = JsonSerializer.Deserialize<BridgeRescueCard>(ln, JsonReadOpts);
                        if (card != null) result.Add(card);
                    }
                    catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "разбор строки rescue_cards.jsonl"); }
                }
            }
            catch (Exception ex) { PanelDiagLog.Warn("ServerManager", ex, "чтение rescue_cards.jsonl"); }

            return result;
        }

        public void Dispose()
        {
            HostFortress.ReleaseSleepBlock();
            HostFortress.Dispose();
            DisposeGaleWatcher();
            Bridge.Dispose();
            _lifecycleLock.Dispose();
        }
    }
}
