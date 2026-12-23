using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ValheimServerPanel.Services
{
    public sealed class PreflightDllEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("relativePath")] public string RelativePath { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
        [JsonPropertyName("isPrimary")] public bool IsPrimary { get; set; }
    }

    public sealed class PreflightRequiredModEntry
    {
        [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
        [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("author")] public string Author { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "Local";
        [JsonPropertyName("scope")] public string Scope { get; set; } = "ServerAndClient";
        [JsonPropertyName("hasServerSync")] public bool HasServerSync { get; set; }
        [JsonPropertyName("dlls")] public List<PreflightDllEntry> Dlls { get; set; } = new();
    }

    public sealed class PreflightClientModEntry
    {
        [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "Local";
        [JsonPropertyName("isForceClientOnly")] public bool IsForceClientOnly { get; set; }
    }

    public sealed class PreflightLockedConfigEntry
    {
        [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    }

    public sealed class PreflightManifest
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("generatedAtUtc")] public string GeneratedAtUtc { get; set; } = "";
        [JsonPropertyName("generatedAtLocal")] public string GeneratedAtLocal { get; set; } = "";
        [JsonPropertyName("expectedValheimVersion")] public string ExpectedValheimVersion { get; set; } = "1.0.32";
        [JsonPropertyName("expectedNetworkVersion")] public string ExpectedNetworkVersion { get; set; } = "42";
        [JsonPropertyName("expectedBepInExVersion")] public string ExpectedBepInExVersion { get; set; } = "5.4.2360";
        [JsonPropertyName("requiredServerMods")] public List<PreflightRequiredModEntry> RequiredServerMods { get; set; } = new();
        [JsonPropertyName("allowedClientMods")] public List<PreflightClientModEntry> AllowedClientMods { get; set; } = new();
        [JsonPropertyName("lockedServerConfigs")] public List<PreflightLockedConfigEntry> LockedServerConfigs { get; set; } = new();
    }

    public sealed class PreflightBundleResult
    {
        public bool Ok { get; init; }
        public string OutputDirectory { get; init; } = "";
        public string ManifestPath { get; init; } = "";
        public string CheckScriptPath { get; init; } = "";
        public string LauncherBatPath { get; init; } = "";
        public int RequiredModCount { get; init; }
        public int AllowedClientModCount { get; init; }
        public int LockedConfigCount { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// Генератор автономного pre-flight чекера клиента друга [B-03]:
    /// modpack_manifest.json + read-only check_client.ps1 + Проверить_Готовность_К_Игре.bat.
    /// </summary>
    public sealed class ClientPreflightGenerator
    {
        public const string ManifestFileName = "modpack_manifest.json";
        public const string CheckScriptFileName = "check_client.ps1";
        public const string LauncherBatFileName = "Проверить_Готовность_К_Игре.bat";

        private static readonly JsonSerializerOptions JsonWriteOpts = new()
        {
            WriteIndented = true
        };

        private static readonly JsonSerializerOptions JsonReadOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly Regex RxValheimLogVersion = new(
            @"Valheim version:\s*(?<ver>\d+\.\d+\.\d+)(?:\s*\(network version\s*(?<net>\d+)\))?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> SystemCfgFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "BepInEx.cfg",
            "com.valheimservertools.panelbridge.cfg",
            "com.jotunn.jotunn.cfg",
            "_shudnal.ConditionalConfigSync.cfg"
        };

        private readonly string _toolsRoot;
        private string? _lastGeneratedBundleDir;

        public ClientPreflightGenerator(string toolsRoot)
        {
            _toolsRoot = toolsRoot;
        }

        /// <summary>
        /// Формирует три файла pre-flight чекера в указанной папке.
        /// </summary>
        public PreflightBundleResult GeneratePreflightBundle(
            string serverDir,
            string galeProfileDir,
            string serverBepinexDir,
            string outputDirectory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(outputDirectory))
                    throw new ArgumentException("Не указан каталог вывода для чекера клиента.", nameof(outputDirectory));

                Directory.CreateDirectory(outputDirectory);

                var manifest = BuildManifest(serverDir, galeProfileDir, serverBepinexDir);

                string manifestPath = Path.Combine(outputDirectory, ManifestFileName);
                string scriptPath = Path.Combine(outputDirectory, CheckScriptFileName);
                string batPath = Path.Combine(outputDirectory, LauncherBatFileName);

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

                File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonWriteOpts), utf8NoBom);
                File.WriteAllText(scriptPath, BuildCheckClientScript(), utf8Bom);
                File.WriteAllText(batPath, BuildLauncherBatContent(), utf8NoBom);

                _lastGeneratedBundleDir = outputDirectory;

                return new PreflightBundleResult
                {
                    Ok = true,
                    OutputDirectory = outputDirectory,
                    ManifestPath = manifestPath,
                    CheckScriptPath = scriptPath,
                    LauncherBatPath = batPath,
                    RequiredModCount = manifest.RequiredServerMods.Count,
                    AllowedClientModCount = manifest.AllowedClientMods.Count,
                    LockedConfigCount = manifest.LockedServerConfigs.Count,
                    Message = $"Готов бандл проверки клиента: обязательных модов {manifest.RequiredServerMods.Count}, клиентских {manifest.AllowedClientMods.Count}, серверных .cfg {manifest.LockedServerConfigs.Count}."
                };
            }
            catch (Exception ex)
            {
                return new PreflightBundleResult
                {
                    Ok = false,
                    OutputDirectory = outputDirectory ?? "",
                    Message = "Ошибка генерации чекера клиента: " + ex.Message
                };
            }
        }

        /// <summary>
        /// Упаковывает последний сгенерированный бандл чекера в отдельный ZIP-архив для отправки друзьям.
        /// </summary>
        public string CreateStandaloneCheckerZip(string targetZipPath)
        {
            if (string.IsNullOrWhiteSpace(targetZipPath))
                throw new ArgumentException("Не указан путь к целевому ZIP-архиву.", nameof(targetZipPath));

            string sourceDir = !string.IsNullOrWhiteSpace(_lastGeneratedBundleDir) && Directory.Exists(_lastGeneratedBundleDir)
                ? _lastGeneratedBundleDir
                : Path.Combine(_toolsRoot, ".cache", "preflight_bundle");

            if (!File.Exists(Path.Combine(sourceDir, ManifestFileName)) ||
                !File.Exists(Path.Combine(sourceDir, CheckScriptFileName)) ||
                !File.Exists(Path.Combine(sourceDir, LauncherBatFileName)))
            {
                string serverDir = "";
                string galeDir = "";
                string serverCfgPath = Path.Combine(_toolsRoot, "server_config.json");
                if (File.Exists(serverCfgPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(serverCfgPath, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("ServerDir", out var sd))
                            serverDir = sd.GetString() ?? "";
                        if (doc.RootElement.TryGetProperty("GaleProfileDir", out var gd))
                            galeDir = gd.GetString() ?? "";
                    }
                    catch { }
                }

                string serverBep = Path.Combine(_toolsRoot, "server_bepinex");
                var gen = GeneratePreflightBundle(serverDir, galeDir, serverBep, sourceDir);
                if (!gen.Ok)
                    throw new InvalidOperationException(gen.Message);
            }

            string? zipParent = Path.GetDirectoryName(targetZipPath);
            if (!string.IsNullOrWhiteSpace(zipParent))
                Directory.CreateDirectory(zipParent);

            using var fs = new FileStream(targetZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8);

            AddDiskFileToZip(zip, Path.Combine(sourceDir, ManifestFileName), ManifestFileName);
            AddDiskFileToZip(zip, Path.Combine(sourceDir, CheckScriptFileName), CheckScriptFileName);
            AddDiskFileToZip(zip, Path.Combine(sourceDir, LauncherBatFileName), LauncherBatFileName);

            return targetZipPath;
        }

        /// <summary>
        /// Формирует свежий автономный ZIP-архив чекера клиента напрямую из указанных каталогов.
        /// </summary>
        public string CreateStandaloneCheckerZip(
            string targetZipPath,
            string serverDir,
            string galeProfileDir,
            string serverBepinexDir)
        {
            string? zipParent = Path.GetDirectoryName(targetZipPath);
            if (!string.IsNullOrWhiteSpace(zipParent))
                Directory.CreateDirectory(zipParent);

            using var fs = new FileStream(targetZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8);
            AddPreflightFilesToArchive(zip, serverDir, galeProfileDir, serverBepinexDir);
            return targetZipPath;
        }

        /// <summary>
        /// Добавляет modpack_manifest.json, check_client.ps1 и Проверить_Готовность_К_Игре.bat
        /// прямо внутрь открытого экспортируемого ZipArchive для друзей.
        /// </summary>
        public void AddPreflightFilesToArchive(
            ZipArchive zip,
            string serverDir,
            string galeProfileDir,
            string serverBepinexDir)
        {
            var manifest = BuildManifest(serverDir, galeProfileDir, serverBepinexDir);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

            WriteBytesEntry(zip, ManifestFileName, utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, JsonWriteOpts)));
            WriteBytesEntry(zip, CheckScriptFileName, utf8Bom.GetPreamble().Concat(utf8Bom.GetBytes(BuildCheckClientScript())).ToArray());
            WriteBytesEntry(zip, LauncherBatFileName, utf8NoBom.GetBytes(BuildLauncherBatContent()));
        }

        /// <summary>
        /// Дописывает 3 файла чекера клиента в уже существующий ZIP-архив.
        /// </summary>
        public void AppendPreflightFilesToExistingZip(
            string existingZipPath,
            string serverDir,
            string galeProfileDir,
            string serverBepinexDir)
        {
            if (string.IsNullOrWhiteSpace(existingZipPath) || !File.Exists(existingZipPath))
                throw new FileNotFoundException("Целевой ZIP-архив не найден.", existingZipPath);

            using var fs = new FileStream(existingZipPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Update, leaveOpen: false, Encoding.UTF8);

            foreach (string name in new[] { ManifestFileName, CheckScriptFileName, LauncherBatFileName })
            {
                var existing = zip.GetEntry(name);
                existing?.Delete();
            }

            AddPreflightFilesToArchive(zip, serverDir, galeProfileDir, serverBepinexDir);
        }

        private PreflightManifest BuildManifest(string serverDir, string galeProfileDir, string serverBepinexDir)
        {
            var (valheimVer, netVer) = DetectValheimVersion(serverDir);
            string bepVer = DetectBepInExVersion(serverBepinexDir);

            var forceClientSet = LoadForceClientOnlySet();
            var syncMods = LoadLastSyncMods();

            var requiredMods = new List<PreflightRequiredModEntry>();
            var allowedClientMods = new List<PreflightClientModEntry>();

            var handledPkgs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var sm in syncMods)
            {
                if (string.IsNullOrWhiteSpace(sm.PackageId) ||
                    sm.PackageId.Equals("_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                handledPkgs.Add(sm.PackageId);

                bool isSkippedClient = sm.ServerAction.Equals("SkippedClient", StringComparison.OrdinalIgnoreCase) ||
                                       sm.Scope.Equals("ClientOnly", StringComparison.OrdinalIgnoreCase) ||
                                       forceClientSet.Contains(sm.PackageId);

                if (isSkippedClient)
                {
                    allowedClientMods.Add(new PreflightClientModEntry
                    {
                        PackageId = sm.PackageId,
                        DisplayName = string.IsNullOrWhiteSpace(sm.DisplayName) ? sm.PackageId : sm.DisplayName,
                        Version = sm.Version,
                        Source = sm.Source,
                        IsForceClientOnly = forceClientSet.Contains(sm.PackageId)
                    });
                    continue;
                }

                var dlls = CollectPackageDlls(sm.PackageId, serverBepinexDir, galeProfileDir, out bool hasServerSync);
                requiredMods.Add(new PreflightRequiredModEntry
                {
                    PackageId = sm.PackageId,
                    FullName = sm.FullName,
                    DisplayName = string.IsNullOrWhiteSpace(sm.DisplayName) ? sm.PackageId : sm.DisplayName,
                    Author = sm.Author,
                    Version = sm.Version,
                    Source = sm.Source,
                    Scope = string.IsNullOrWhiteSpace(sm.Scope) ? "ServerAndClient" : sm.Scope,
                    HasServerSync = hasServerSync,
                    Dlls = dlls
                });
            }

            // Фолбэк: если last_sync_report.json пуст или отсутствовал, добираем из server_bepinex\plugins
            string pluginsDir = Path.Combine(serverBepinexDir, "plugins");
            if (requiredMods.Count == 0 && Directory.Exists(pluginsDir))
            {
                foreach (string dir in Directory.GetDirectories(pluginsDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string pkgId = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(pkgId) ||
                        pkgId.Equals("_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase) ||
                        handledPkgs.Contains(pkgId))
                    {
                        continue;
                    }

                    string version = ReadManifestVersion(dir);
                    var dlls = CollectPackageDlls(pkgId, serverBepinexDir, galeProfileDir, out bool hasServerSync);
                    requiredMods.Add(new PreflightRequiredModEntry
                    {
                        PackageId = pkgId,
                        FullName = !string.IsNullOrWhiteSpace(version) ? $"{pkgId}-{version}" : pkgId,
                        DisplayName = pkgId.Contains('-') ? pkgId[(pkgId.IndexOf('-') + 1)..] : pkgId,
                        Author = pkgId.Contains('-') ? pkgId[..pkgId.IndexOf('-')] : "",
                        Version = version,
                        Source = "Local",
                        Scope = "ServerAndClient",
                        HasServerSync = hasServerSync,
                        Dlls = dlls
                    });
                }
            }

            // Контрольные суммы заблокированных/серверных .cfg
            var lockedConfigs = new List<PreflightLockedConfigEntry>();
            string configDir = Path.Combine(serverBepinexDir, "config");
            if (Directory.Exists(configDir))
            {
                foreach (string cfgPath in Directory.GetFiles(configDir, "*.cfg", SearchOption.TopDirectoryOnly)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(cfgPath);
                    if (SystemCfgFiles.Contains(name))
                        continue;

                    var fi = new FileInfo(cfgPath);
                    lockedConfigs.Add(new PreflightLockedConfigEntry
                    {
                        FileName = name,
                        Sha256 = ComputeSha256Hex(cfgPath),
                        SizeBytes = fi.Length
                    });
                }
            }

            return new PreflightManifest
            {
                SchemaVersion = 1,
                GeneratedAtUtc = DateTime.UtcNow.ToString("o"),
                GeneratedAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ExpectedValheimVersion = valheimVer,
                ExpectedNetworkVersion = netVer,
                ExpectedBepInExVersion = bepVer,
                RequiredServerMods = requiredMods.OrderBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase).ToList(),
                AllowedClientMods = allowedClientMods.OrderBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase).ToList(),
                LockedServerConfigs = lockedConfigs
            };
        }

        private List<PreflightDllEntry> CollectPackageDlls(
            string packageId,
            string serverBepinexDir,
            string galeProfileDir,
            out bool hasServerSync)
        {
            hasServerSync = false;
            var entries = new List<PreflightDllEntry>();
            var pkgDir = FindPackageDir(packageId, serverBepinexDir, galeProfileDir, out string subFolder);
            if (string.IsNullOrWhiteSpace(pkgDir) || !Directory.Exists(pkgDir))
                return entries;

            var allDlls = Directory.GetFiles(pkgDir, "*.dll", SearchOption.AllDirectories)
                .Where(p => !p.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var nonAux = allDlls.Where(p => !IsAuxiliaryDll(Path.GetFileName(p), packageId)).ToList();
            var pool = nonAux.Count > 0 ? nonAux : allDlls;

            string shortTok = NormalizeToken(packageId.Contains('-') ? packageId[(packageId.IndexOf('-') + 1)..] : packageId);
            string? bestPrimary = pool
                .OrderBy(p => shortTok.Length > 0 && NormalizeToken(Path.GetFileNameWithoutExtension(p)).Contains(shortTok) ? 0 : 1)
                .ThenByDescending(p => new FileInfo(p).Length)
                .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            foreach (string dllPath in pool)
            {
                string dllName = Path.GetFileName(dllPath);
                var fi = new FileInfo(dllPath);
                var audit = ModDiffService.InspectDll(dllPath);
                if (audit.HasServerSync)
                    hasServerSync = true;

                string rel = Path.GetRelativePath(Path.Combine(pkgDir, "..", ".."), dllPath).Replace('\\', '/');
                if (rel.StartsWith("..", StringComparison.Ordinal))
                    rel = $"{subFolder}/{packageId}/{dllName}";

                entries.Add(new PreflightDllEntry
                {
                    Name = dllName,
                    RelativePath = rel,
                    Sha256 = ComputeSha256Hex(dllPath),
                    SizeBytes = fi.Length,
                    IsPrimary = string.Equals(dllPath, bestPrimary, StringComparison.OrdinalIgnoreCase)
                });
            }

            return entries;
        }

        private static string? FindPackageDir(string packageId, string serverBepinexDir, string galeProfileDir, out string subFolder)
        {
            subFolder = "plugins";
            string[] roots =
            {
                serverBepinexDir,
                !string.IsNullOrWhiteSpace(galeProfileDir) ? Path.Combine(galeProfileDir, "BepInEx") : ""
            };

            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;
                foreach (string sub in new[] { "plugins", "patchers" })
                {
                    string cand = Path.Combine(root, sub, packageId);
                    if (Directory.Exists(cand))
                    {
                        subFolder = sub;
                        return cand;
                    }
                }
            }
            return null;
        }

        private static bool IsAuxiliaryDll(string dllName, string packageId)
        {
            string low = dllName.ToLowerInvariant();
            string pkgLow = packageId.ToLowerInvariant();
            if (low.StartsWith("unity.") || low.StartsWith("system.") || low.StartsWith("microsoft.") || low.StartsWith("mono."))
                return true;
            if (low == "0harmony.dll" || low == "harmony.dll" || low.EndsWith("detector.dll"))
                return true;
            if (low == "newtonsoft.json.dll" && !pkgLow.Contains("jsondotnet"))
                return true;
            if (low == "yamldotnet.dll" && !pkgLow.Contains("yamldotnet"))
                return true;
            return false;
        }

        private (string Version, string NetworkVersion) DetectValheimVersion(string serverDir)
        {
            string logPath = Path.Combine(_toolsRoot, "logs", "server_latest.log");
            if (File.Exists(logPath))
            {
                try
                {
                    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs);
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        var m = RxValheimLogVersion.Match(line);
                        if (m.Success)
                        {
                            string ver = m.Groups["ver"].Value;
                            string net = m.Groups["net"].Success ? m.Groups["net"].Value : "42";
                            return (ver, net);
                        }
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(serverDir))
            {
                string logDir = Path.Combine(serverDir, "logs");
                if (Directory.Exists(logDir))
                {
                    try
                    {
                        var newestLog = Directory.GetFiles(logDir, "*.log")
                            .OrderByDescending(File.GetLastWriteTimeUtc)
                            .FirstOrDefault();
                        if (newestLog != null)
                        {
                            string sample = File.ReadAllText(newestLog);
                            var m = RxValheimLogVersion.Match(sample);
                            if (m.Success)
                                return (m.Groups["ver"].Value, m.Groups["net"].Success ? m.Groups["net"].Value : "42");
                        }
                    }
                    catch { }
                }
            }

            return ("1.0.32", "42");
        }

        private static string DetectBepInExVersion(string serverBepinexDir)
        {
            try
            {
                string bepDll = Path.Combine(serverBepinexDir, "core", "BepInEx.dll");
                if (File.Exists(bepDll))
                {
                    var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(bepDll);
                    if (!string.IsNullOrWhiteSpace(vi.FileVersion))
                        return vi.FileVersion;
                }
            }
            catch { }
            return "5.4.2360";
        }

        private sealed class SyncModRow
        {
            public string PackageId { get; set; } = "";
            public string FullName { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string Author { get; set; } = "";
            public string Version { get; set; } = "";
            public string Source { get; set; } = "Local";
            public string Scope { get; set; } = "";
            public string ServerAction { get; set; } = "";
        }

        private List<SyncModRow> LoadLastSyncMods()
        {
            var result = new List<SyncModRow>();
            string path = Path.Combine(_toolsRoot, "logs", "last_sync_report.json");
            if (!File.Exists(path))
                return result;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                if (!doc.RootElement.TryGetProperty("mods", out var modsEl) || modsEl.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (var item in modsEl.EnumerateArray())
                {
                    string pid = ReadStr(item, "packageId");
                    if (string.IsNullOrWhiteSpace(pid))
                        continue;

                    result.Add(new SyncModRow
                    {
                        PackageId = pid,
                        FullName = ReadStr(item, "fullName"),
                        DisplayName = ReadStr(item, "displayName"),
                        Author = ReadStr(item, "author"),
                        Version = ReadStr(item, "version"),
                        Source = ReadStr(item, "source"),
                        Scope = ReadStr(item, "scope"),
                        ServerAction = ReadStr(item, "serverAction")
                    });
                }
            }
            catch { }

            return result;
        }

        private HashSet<string> LoadForceClientOnlySet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cfgPath = Path.Combine(_toolsRoot, "server_config.json");
            if (!File.Exists(cfgPath))
                return set;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("ForceClientOnlyMods", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        string val = el.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(val))
                            set.Add(val);
                    }
                }
            }
            catch { }

            return set;
        }

        private static string ReadManifestVersion(string packageDir)
        {
            try
            {
                string mfPath = Path.Combine(packageDir, "manifest.json");
                if (!File.Exists(mfPath))
                    return "";
                using var doc = JsonDocument.Parse(File.ReadAllText(mfPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("version_number", out var ver))
                    return ver.GetString() ?? "";
            }
            catch { }
            return "";
        }

        private static string ComputeSha256Hex(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] hash = SHA256.HashData(fs);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch
            {
                return "";
            }
        }

        private static string NormalizeToken(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return "";
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch))
                    sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        private static string ReadStr(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
            return "";
        }

        private static void AddDiskFileToZip(ZipArchive zip, string diskPath, string entryName)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var inStream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var outStream = entry.Open();
            inStream.CopyTo(outStream);
        }

        private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var outStream = entry.Open();
            outStream.Write(data, 0, data.Length);
        }

        private static string BuildLauncherBatContent()
        {
            // Строго английский текст в .bat для безопасности в любой кодировке cmd.exe
            return string.Join("\r\n", new[]
            {
                "@echo off",
                "chcp 65001 >nul",
                "title Valheim Client Pre-Flight Check",
                "powershell -NoProfile -ExecutionPolicy Bypass -File \"%~dp0check_client.ps1\"",
                "echo.",
                "pause"
            }) + "\r\n";
        }

        private static string BuildCheckClientScript()
        {
            return """
[CmdletBinding()]
param(
    [string]$ManifestPath = '',
    [string]$ProfilePath = '',
    [string]$GamePath = '',
    [switch]$NoDialog,
    [switch]$StrictExitCode
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$scriptDir = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} else {
    Split-Path -Path $MyInvocation.MyCommand.Path -Parent
}

if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
    $ManifestPath = Join-Path $scriptDir 'modpack_manifest.json'
}

Write-Host '============================================================' -ForegroundColor Cyan
Write-Host '  Проверка готовности клиента Valheim к входу на сервер' -ForegroundColor Cyan
Write-Host '  Режим: только чтение (никакие файлы не изменяются)' -ForegroundColor DarkGray
Write-Host '============================================================' -ForegroundColor Cyan
Write-Host ''

if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
    Write-Host "[ОШИБКА] Не найден файл манифеста: $ManifestPath" -ForegroundColor Red
    Write-Host 'Убедитесь, что вы распаковали весь архив в одну папку.' -ForegroundColor Yellow
    exit 2
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()

try {
    $manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
} catch {
    Write-Host "[ОШИБКА] Не удалось прочитать modpack_manifest.json: $($_.Exception.Message)" -ForegroundColor Red
    exit 2
}

function Get-FileSha256Hex {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return ''
    }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = $null
    try {
        $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $hash = $sha.ComputeHash($stream)
        return ([System.BitConverter]::ToString($hash)).Replace('-', '').ToLowerInvariant()
    } catch {
        return ''
    } finally {
        if ($null -ne $stream) { $stream.Dispose() }
        $sha.Dispose()
    }
}

function Find-ClientProfile {
    $candidates = New-Object System.Collections.Generic.List[string]
    $appData = [Environment]::GetFolderPath('ApplicationData')
    $roots = @(
        (Join-Path $appData 'com.kesomannen.gale\valheim\profiles\valheim\profiles'),
        (Join-Path $appData 'com.kesomannen.gale\valheim\profiles'),
        (Join-Path $appData 'r2modmanPlus-local\Valheim\profiles')
    )

    foreach ($r in $roots) {
        if (-not (Test-Path -LiteralPath $r -PathType Container)) { continue }
        # Приоритет профилю ValheimServer
        $exact = Join-Path $r 'ValheimServer'
        if (Test-Path -LiteralPath (Join-Path $exact 'BepInEx\plugins') -PathType Container) {
            return $exact
        }
        $subDirs = @(Get-ChildItem -LiteralPath $r -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending)
        foreach ($sd in $subDirs) {
            if (Test-Path -LiteralPath (Join-Path $sd.FullName 'BepInEx\plugins') -PathType Container) {
                $candidates.Add($sd.FullName)
            }
        }
    }

    if ($candidates.Count -gt 0) {
        return $candidates[0]
    }
    return ''
}

function Find-ValheimGameDir {
    $possible = New-Object System.Collections.Generic.List[string]
    $possible.Add('C:\Program Files (x86)\Steam\steamapps\common\Valheim')
    $possible.Add('D:\SteamLibrary\steamapps\common\Valheim')
    $possible.Add('E:\SteamLibrary\steamapps\common\Valheim')
    $possible.Add('C:\SteamLibrary\steamapps\common\Valheim')

    try {
        $reg = Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue
        if ($reg -and $reg.SteamPath) {
            $sp = ($reg.SteamPath -replace '/', '\')
            $possible.Add((Join-Path $sp 'steamapps\common\Valheim'))
            $vdf = Join-Path $sp 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf -PathType Leaf) {
                $vdfText = Get-Content -LiteralPath $vdf -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
                foreach ($m in [regex]::Matches($vdfText, '"path"\s+"([^"]+)"')) {
                    $lib = $m.Groups[1].Value.Replace('\\', '\')
                    $possible.Add((Join-Path $lib 'steamapps\common\Valheim'))
                }
            }
        }
    } catch { }

    foreach ($p in $possible) {
        if (Test-Path -LiteralPath (Join-Path $p 'valheim.exe') -PathType Leaf) {
            return $p
        }
    }
    return ''
}

function Get-DetectedGameVersion {
    param([string]$ValheimDir)
    # 1. Пробуем свежий Player.log клиента (самый точный источник версии игры)
    $userProfile = [Environment]::GetFolderPath('UserProfile')
    $playerLog = Join-Path $userProfile 'AppData\LocalLow\IronGate\Valheim\Player.log'
    if (Test-Path -LiteralPath $playerLog -PathType Leaf) {
        try {
            $stream = [System.IO.File]::Open($playerLog, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
            $sr = New-Object System.IO.StreamReader($stream)
            try {
                for ($i = 0; $i -lt 120 -and -not $sr.EndOfStream; $i++) {
                    $ln = $sr.ReadLine()
                    if ($ln -match 'Valheim version:\s*(\d+\.\d+\.\d+)') {
                        return $Matches[1]
                    }
                }
            } finally {
                $sr.Dispose()
                $stream.Dispose()
            }
        } catch { }
    }

    # 2. Фолбэк: проверяем Steam buildid в appmanifest_892970.acf (клиент) / appmanifest_896660.acf (сервер)
    if (-not [string]::IsNullOrWhiteSpace($ValheimDir)) {
        $steamAppsDir = Split-Path (Split-Path $ValheimDir -Parent) -Parent
        foreach ($acfName in @('appmanifest_892970.acf', 'appmanifest_896660.acf')) {
            $manifestAcf = Join-Path $steamAppsDir $acfName
            if (Test-Path -LiteralPath $manifestAcf -PathType Leaf) {
                try {
                    $acf = Get-Content -LiteralPath $manifestAcf -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
                    if ($acf -match '"buildid"\s+"(\d+)"') {
                        return "build $($Matches[1])"
                    }
                } catch { }
            }
        }
    }
    return ''
}

function Test-HasServerSyncMarker {
    param([string]$DllPath)
    try {
        $bytes = [System.IO.File]::ReadAllBytes($DllPath)
        $text = [System.Text.Encoding]::ASCII.GetString($bytes)
        return ($text.Contains('ServerSync') -and $text.Contains('ConfigSync'))
    } catch {
        return $false
    }
}

# Поиск профиля Gale / r2modman
if ([string]::IsNullOrWhiteSpace($ProfilePath)) {
    $ProfilePath = Find-ClientProfile
}

if ([string]::IsNullOrWhiteSpace($ProfilePath) -or -not (Test-Path -LiteralPath $ProfilePath -PathType Container)) {
    if ($NoDialog) {
        Write-Host '[ОШИБКА] Профиль Gale или r2modman не найден автоматически.' -ForegroundColor Red
        exit 2
    }
    Write-Host '[ИНФО] Профиль не найден автоматически. Выберите папку профиля вручную...' -ForegroundColor Yellow
    Add-Type -AssemblyName System.Windows.Forms
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.Description = 'Выберите папку профиля Valheim (внутри неё должна быть папка BepInEx)'
    $dlg.ShowNewFolderButton = $false
    if ($dlg.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) {
        Write-Host '[ОТМЕНА] Выбор папки отменён.' -ForegroundColor Yellow
        exit 2
    }
    $ProfilePath = $dlg.SelectedPath
}

if ([string]::IsNullOrWhiteSpace($GamePath)) {
    $GamePath = Find-ValheimGameDir
}

$criticalIssues = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

Write-Host "Профиль : $ProfilePath" -ForegroundColor White
Write-Host "Эталон  : Valheim $($manifest.expectedValheimVersion), BepInEx $($manifest.expectedBepInExVersion)" -ForegroundColor DarkGray
Write-Host ''

# 1. Версия Valheim
$detectedGameVer = Get-DetectedGameVersion -ValheimDir $GamePath
if (-not [string]::IsNullOrWhiteSpace($detectedGameVer)) {
    if ($detectedGameVer -eq [string]$manifest.expectedValheimVersion) {
        Write-Host "[OK] Версия Valheim совпадает: $detectedGameVer" -ForegroundColor Green
    } elseif ($detectedGameVer.StartsWith('build ')) {
        Write-Host "[ИНФО] Игра найдена ($detectedGameVer). Точная версия проверяется после запуска в Player.log." -ForegroundColor DarkCyan
    } else {
        $msg = "Отличается версия Valheim (у вас $detectedGameVer, на сервере $($manifest.expectedValheimVersion))"
        $criticalIssues.Add($msg)
        Write-Host "[ОШИБКА] $msg" -ForegroundColor Red
    }
} else {
    Write-Host '[ИНФО] Точную версию клиента не удалось определить (Player.log отсутствует).' -ForegroundColor DarkGray
}

# 2. Проверка BepInEx
$bepInExDir = Join-Path $ProfilePath 'BepInEx'
$bepDllPath = Join-Path $bepInExDir 'core\BepInEx.dll'
if (-not (Test-Path -LiteralPath $bepDllPath -PathType Leaf)) {
    $msg = 'Не установлен BepInEx (не найден BepInEx\core\BepInEx.dll)'
    $criticalIssues.Add($msg)
    Write-Host "[ОШИБКА] $msg" -ForegroundColor Red
} else {
    $bepVer = ''
    try { $bepVer = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($bepDllPath).FileVersion } catch { }
    Write-Host "[OK] BepInEx найден ($bepVer)" -ForegroundColor Green
}

# 3. Индексируем установленные пакеты клиента
$installedPkgs = @{}
foreach ($sub in @('plugins', 'patchers')) {
    $subDir = Join-Path $bepInExDir $sub
    if (-not (Test-Path -LiteralPath $subDir -PathType Container)) { continue }
    Get-ChildItem -LiteralPath $subDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.Name.EndsWith('.old', [System.StringComparison]::OrdinalIgnoreCase)) { return }
        if (-not $installedPkgs.ContainsKey($_.Name)) {
            $installedPkgs[$_.Name] = New-Object System.Collections.Generic.List[string]
        }
        $installedPkgs[$_.Name].Add($_.FullName)
    }
}

$expectedAllowed = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

# 4. Проверка обязательных серверных и ServerSync модов
$okCount = 0
foreach ($mod in @($manifest.requiredServerMods)) {
    $pkgId = [string]$mod.packageId
    $disp = [string]$mod.displayName
    $expVer = [string]$mod.version
    $null = $expectedAllowed.Add($pkgId)

    if (-not $installedPkgs.ContainsKey($pkgId)) {
        $msg = "Не хватает мода $disp v$expVer ($pkgId)"
        $criticalIssues.Add($msg)
        Write-Host "[НЕТ] $msg" -ForegroundColor Red
        continue
    }

    $dirs = $installedPkgs[$pkgId]
    # Проверяем версию по manifest.json (если есть)
    $clientVer = ''
    foreach ($d in $dirs) {
        $mfPath = Join-Path $d 'manifest.json'
        if (Test-Path -LiteralPath $mfPath -PathType Leaf) {
            try {
                $mf = Get-Content -LiteralPath $mfPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($mf -and $mf.PSObject.Properties['version_number']) {
                    $clientVer = [string]$mf.version_number
                    break
                }
            } catch { }
        }
    }

    $verMismatch = (-not [string]::IsNullOrWhiteSpace($expVer) -and -not [string]::IsNullOrWhiteSpace($clientVer) -and $clientVer -ne $expVer)
    if ($verMismatch) {
        $msg = "Отличается версия мода $disp (у вас v$clientVer, на сервере v$expVer)"
        $criticalIssues.Add($msg)
        Write-Host "[ВЕРСИЯ] $msg" -ForegroundColor Red
        continue
    }

    # Проверка SHA-256 основных DLL
    $hashProblem = $false
    foreach ($dll in @($mod.dlls)) {
        $dllName = [string]$dll.name
        $expHash = [string]$dll.sha256
        if ([string]::IsNullOrWhiteSpace($expHash)) { continue }

        $foundDllPath = ''
        foreach ($d in $dirs) {
            $cand = @(Get-ChildItem -LiteralPath $d -Filter $dllName -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1)
            if ($cand.Count -gt 0) {
                $foundDllPath = $cand[0].FullName
                break
            }
        }

        if ([string]::IsNullOrWhiteSpace($foundDllPath)) {
            $msg = "В моде $disp отсутствует файл $dllName"
            $criticalIssues.Add($msg)
            Write-Host "[DLL] $msg" -ForegroundColor Red
            $hashProblem = $true
            break
        }

        $actualHash = Get-FileSha256Hex -Path $foundDllPath
        if ($actualHash -ne $expHash) {
            $msg = "Отличается хэш DLL $dllName в моде $disp (файл устарел или изменён)"
            $criticalIssues.Add($msg)
            Write-Host "[ХЭШ] $msg" -ForegroundColor Red
            $hashProblem = $true
            break
        }
    }

    if (-not $hashProblem) {
        $okCount++
    }
}

Write-Host "[OK] Обязательные серверные моды совпали: $okCount / $(@($manifest.requiredServerMods).Count)" -ForegroundColor $(if ($okCount -eq @($manifest.requiredServerMods).Count) { 'Green' } else { 'Yellow' })

# 5. Разрешённые клиентские моды
foreach ($cm in @($manifest.allowedClientMods)) {
    $null = $expectedAllowed.Add([string]$cm.packageId)
}

# 6. Поиск лишних потенциально конфликтующих модов
foreach ($pkgId in ($installedPkgs.Keys | Sort-Object)) {
    if ($pkgId -ieq '_ValheimPanelBridge') { continue }
    if ($expectedAllowed.Contains($pkgId)) { continue }

    $dirs = $installedPkgs[$pkgId]
    $isServerSync = $false
    foreach ($d in $dirs) {
        $dlls = @(Get-ChildItem -LiteralPath $d -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue)
        foreach ($df in $dlls) {
            if (Test-HasServerSyncMarker -DllPath $df.FullName) {
                $isServerSync = $true
                break
            }
        }
        if ($isServerSync) { break }
    }

    if ($isServerSync) {
        $msg = "Лишний конфликтующий серверный мод (ServerSync): $pkgId"
        $criticalIssues.Add($msg)
        Write-Host "[КОНФЛИКТ] $msg" -ForegroundColor Red
    } else {
        $msg = "Лишний мод, которого нет в сборке сервера: $pkgId"
        $warnings.Add($msg)
        Write-Host "[ВНИМАНИЕ] $msg" -ForegroundColor Yellow
    }
}

# 7. Контрольные суммы заблокированных серверных .cfg (информативно)
$cfgDir = Join-Path $bepInExDir 'config'
$cfgDiffCount = 0
if (Test-Path -LiteralPath $cfgDir -PathType Container) {
    foreach ($lc in @($manifest.lockedServerConfigs)) {
        $cfgFile = Join-Path $cfgDir ([string]$lc.fileName)
        if (-not (Test-Path -LiteralPath $cfgFile -PathType Leaf)) { continue }
        $actualCfgHash = Get-FileSha256Hex -Path $cfgFile
        if ($actualCfgHash -and $actualCfgHash -ne [string]$lc.sha256) {
            $cfgDiffCount++
        }
    }
}
if ($cfgDiffCount -gt 0) {
    $msg = "Локальные файлы .cfg отличаются от сервера ($cfgDiffCount шт.) - заблокированные ключи ServerSync подтянет при входе."
    $warnings.Add($msg)
    Write-Host "[ИНФО] $msg" -ForegroundColor DarkCyan
}

$sw.Stop()
Write-Host ''
Write-Host '============================================================' -ForegroundColor Cyan

if ($criticalIssues.Count -eq 0 -and $warnings.Count -eq 0) {
    Write-Host '[ОТЛИЧНО] Клиент на 100% готов к входу!' -ForegroundColor Green
} elseif ($criticalIssues.Count -eq 0) {
    Write-Host '[ОТЛИЧНО] Клиент на 100% готов к входу! (есть мелкие примечания выше)' -ForegroundColor Green
} else {
    Write-Host ("[ТРЕБУЕТСЯ ВНИМАНИЕ] Найдено несовпадений: {0}" -f $criticalIssues.Count) -ForegroundColor Red
    Write-Host 'Исправьте пункты выше в Gale (или распакуйте свежий пакет от хоста) и запустите проверку снова.' -ForegroundColor Yellow
}

Write-Host ("Время проверки: {0:0.00} с" -f $sw.Elapsed.TotalSeconds) -ForegroundColor DarkGray
Write-Host '============================================================' -ForegroundColor Cyan

if ($StrictExitCode -and $criticalIssues.Count -gt 0) {
    exit 1
}
exit 0
""";
        }
    }
}
