using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ValheimServerPanel.Services
{
    public sealed class GaleSnapshotDll
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
    }

    public sealed class GaleSnapshotMod
    {
        [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
        [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("author")] public string Author { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "Local";
        [JsonPropertyName("scope")] public string Scope { get; set; } = "";
        [JsonPropertyName("serverAction")] public string ServerAction { get; set; } = "";
        [JsonPropertyName("primaryDll")] public string PrimaryDll { get; set; } = "";
        [JsonPropertyName("primaryDllHash")] public string PrimaryDllHash { get; set; } = "";
        [JsonPropertyName("dlls")] public List<GaleSnapshotDll> Dlls { get; set; } = new();
        [JsonPropertyName("configFileName")] public string ConfigFileName { get; set; } = "";
        [JsonPropertyName("cfgSchema")] public Dictionary<string, List<string>> CfgSchema { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class GaleSnapshot
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("snapshotId")] public string SnapshotId { get; set; } = "";
        [JsonPropertyName("timestampUtc")] public string TimestampUtc { get; set; } = "";
        [JsonPropertyName("timestampLocal")] public string TimestampLocal { get; set; } = "";
        [JsonPropertyName("profileDir")] public string ProfileDir { get; set; } = "";
        [JsonPropertyName("targetDir")] public string TargetDir { get; set; } = "";
        [JsonPropertyName("fingerprint")] public string Fingerprint { get; set; } = "";
        [JsonPropertyName("modCount")] public int ModCount { get; set; }
        [JsonPropertyName("mods")] public List<GaleSnapshotMod> Mods { get; set; } = new();
    }

    public sealed class GaleSnapshotDescriptor
    {
        public string FilePath { get; init; } = "";
        public string FileName { get; init; } = "";
        public string DisplayLabel { get; init; } = "";
        public string TimestampLocal { get; init; } = "";
        public int ModCount { get; init; }
        public bool IsLatest { get; init; }
        public bool IsPrevious { get; init; }

        public override string ToString() => DisplayLabel;
    }

    /// <summary>
    /// Результат быстрого нативного сканирования DLL через System.Reflection.Metadata.PEReader
    /// без загрузки сборки в память процесса и без блокировки файла.
    /// </summary>
    public sealed class DllInspectionResult
    {
        public string DllPath { get; init; } = "";
        public string DllName { get; init; } = "";
        public bool Ok { get; init; }
        public string ErrorMessage { get; init; } = "";
        public bool HasServerSync { get; init; }
        public bool ReferencesAssemblyValheim { get; init; }
        public bool ReferencesBepInEx { get; init; }
        public bool ReferencesHarmony { get; init; }
        public bool ReferencesJotunn { get; init; }
        public string TargetFramework { get; init; } = "Не определён";
        public string AssemblyVersion { get; init; } = "";
    }

    public sealed class ModDiffEntry
    {
        public string PackageId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string Author { get; init; } = "";
        public string Source { get; init; } = "";
        public string Scope { get; init; } = "";
        public string ChangeKind { get; init; } = ""; // Added, Removed, Updated, HashChanged, Unchanged
        public string OldVersion { get; init; } = "";
        public string NewVersion { get; init; } = "";
        public bool IsMajorBump { get; init; }
        public bool IsDowngrade { get; init; }
        public bool HashChanged { get; init; }
        public bool HasServerSync { get; init; }
        public bool ReferencesAssemblyValheim { get; init; }
        public string TargetFramework { get; init; } = "";
        public string PrimaryDll { get; init; } = "";
        public string ConfigFileName { get; init; } = "";
        public bool IsPrimarySuspect { get; init; }
        public string SuspectReasonRu { get; init; } = "";
        public List<string> AddedCfgKeys { get; init; } = new();
        public List<string> RemovedCfgKeys { get; init; } = new();
        public DllInspectionResult? DllAudit { get; init; }

        public bool HasCfgChanges => AddedCfgKeys.Count > 0 || RemovedCfgKeys.Count > 0;
        public string ScopeRu => Scope switch
        {
            "ServerAndClient" => "Сервер и клиент",
            "Library" => "Библиотека",
            "ClientOnly" => "Только клиент",
            _ => Scope
        };
    }

    public sealed class ModDiffReport
    {
        public bool IsSingleSnapshotBaseline { get; init; }
        public string OldSnapshotLabel { get; init; } = "";
        public string NewSnapshotLabel { get; init; } = "";
        public int TotalMods { get; init; }
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
        public int UpdatedCount { get; init; }
        public int MajorBumpCount { get; init; }
        public int HashOnlyChangedCount { get; init; }
        public int CfgChangedCount { get; init; }
        public int ServerSyncCount { get; init; }
        public string PrimarySuspectPackageId { get; init; } = "";
        public string PrimarySuspectTitleRu { get; init; } = "";
        public CrashDiagnosisCard? LatestCrashCard { get; init; }
        public List<ModDiffEntry> Added { get; init; } = new();
        public List<ModDiffEntry> Removed { get; init; } = new();
        public List<ModDiffEntry> Updated { get; init; } = new();
        public List<ModDiffEntry> CfgChanges { get; init; } = new();
        public List<ModDiffEntry> AllEntries { get; init; } = new();
        public List<DllInspectionResult> DllAudits { get; init; } = new();
    }

    /// <summary>
    /// Сервис семантического диффа снимков Gale [C-01] и безопасного сканирования DLL через PEReader.
    /// </summary>
    public sealed class ModDiffService
    {
        private static readonly JsonSerializerOptions JsonReadOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly Regex RxNumericVersion = new(@"\d+(?:\.\d+){1,3}", RegexOptions.Compiled);

        private readonly string _toolsRoot;
        public string SnapshotsDir => Path.Combine(_toolsRoot, ".cache", "gale_snapshots");

        public ModDiffService(string toolsRoot)
        {
            _toolsRoot = toolsRoot;
        }

        /// <summary>
        /// Возвращает список доступных снимков из .cache\gale_snapshots\.
        /// </summary>
        public List<GaleSnapshotDescriptor> ListAvailableSnapshots()
        {
            var result = new List<GaleSnapshotDescriptor>();
            if (!Directory.Exists(SnapshotsDir))
                return result;

            string latestPath = Path.Combine(SnapshotsDir, "latest.json");
            string prevPath = Path.Combine(SnapshotsDir, "previous.json");

            if (File.Exists(latestPath))
                TryAddDescriptor(result, latestPath, isLatest: true, isPrevious: false);

            if (File.Exists(prevPath))
                TryAddDescriptor(result, prevPath, isLatest: false, isPrevious: true);

            try
            {
                var files = Directory.GetFiles(SnapshotsDir, "snapshot_*.json")
                    .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                foreach (string file in files)
                    TryAddDescriptor(result, file, isLatest: false, isPrevious: false);
            }
            catch
            {
                // Возвращаем уже собранные дескрипторы.
            }

            return result;
        }

        /// <summary>
        /// Загружает конкретный снимок JSON без блокировки файла.
        /// </summary>
        public static GaleSnapshot? LoadSnapshot(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<GaleSnapshot>(fs, JsonReadOpts);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Быстро анализирует метаданные DLL через встроенный .NET 8 PEReader без загрузки сборки в память.
        /// </summary>
        public static DllInspectionResult InspectDll(string dllPath)
        {
            string dllName = Path.GetFileName(dllPath);
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                return new DllInspectionResult
                {
                    DllPath = dllPath,
                    DllName = dllName,
                    Ok = false,
                    ErrorMessage = "Файл DLL не найден"
                };
            }

            try
            {
                using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var peReader = new PEReader(fs);
                if (!peReader.HasMetadata)
                {
                    return new DllInspectionResult
                    {
                        DllPath = dllPath,
                        DllName = dllName,
                        Ok = false,
                        ErrorMessage = "Нативная библиотека без CLR-метаданных"
                    };
                }

                var reader = peReader.GetMetadataReader();
                bool hasServerSync = false;
                bool refsValheim = false;
                bool refsBepInEx = false;
                bool refsHarmony = false;
                bool refsJotunn = false;
                string targetFramework = "Не определён";
                string asmVersion = "";

                if (reader.IsAssembly)
                {
                    var asmDef = reader.GetAssemblyDefinition();
                    asmVersion = asmDef.Version?.ToString() ?? "";

                    // Читаем TargetFrameworkAttribute на уровне сборки
                    foreach (var attrHandle in asmDef.GetCustomAttributes())
                    {
                        var attr = reader.GetCustomAttribute(attrHandle);
                        string attrTypeName = GetAttributeTypeName(reader, attr.Constructor);
                        if (attrTypeName.EndsWith("TargetFrameworkAttribute", StringComparison.Ordinal))
                        {
                            string? tf = ReadFirstStringAttributeArg(reader, attr.Value);
                            if (!string.IsNullOrWhiteSpace(tf))
                                targetFramework = ShortenTargetFramework(tf);
                        }
                    }
                }

                // Проверяем ссылки на сборки
                foreach (var refHandle in reader.AssemblyReferences)
                {
                    var asmRef = reader.GetAssemblyReference(refHandle);
                    string refName = reader.GetString(asmRef.Name);
                    if (refName.Equals("assembly_valheim", StringComparison.OrdinalIgnoreCase) ||
                        refName.Equals("assembly_valheim_r", StringComparison.OrdinalIgnoreCase))
                    {
                        refsValheim = true;
                    }
                    else if (refName.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                    {
                        refsBepInEx = true;
                    }
                    else if (refName.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) ||
                             refName.Equals("Harmony", StringComparison.OrdinalIgnoreCase))
                    {
                        refsHarmony = true;
                    }
                    else if (refName.Equals("Jotunn", StringComparison.OrdinalIgnoreCase))
                    {
                        refsJotunn = true;
                    }
                    else if (refName.Contains("ServerSync", StringComparison.OrdinalIgnoreCase))
                    {
                        hasServerSync = true;
                    }
                }

                // Проверяем встроенные типы ServerSync / ConfigSync (ILRepack/вклеенный ServerSync)
                if (!hasServerSync)
                {
                    foreach (var typeHandle in reader.TypeDefinitions)
                    {
                        var typeDef = reader.GetTypeDefinition(typeHandle);
                        string ns = reader.GetString(typeDef.Namespace);
                        string name = reader.GetString(typeDef.Name);
                        if ((ns.Equals("ServerSync", StringComparison.OrdinalIgnoreCase) ||
                             ns.StartsWith("ServerSync.", StringComparison.OrdinalIgnoreCase) ||
                             ns.EndsWith(".ServerSync", StringComparison.OrdinalIgnoreCase)) &&
                            (name.Equals("ConfigSync", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("SyncedConfigEntry", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("ConfigSync", StringComparison.OrdinalIgnoreCase)))
                        {
                            hasServerSync = true;
                            break;
                        }
                    }
                }

                if (!hasServerSync)
                {
                    foreach (var refHandle in reader.TypeReferences)
                    {
                        var typeRef = reader.GetTypeReference(refHandle);
                        string ns = reader.GetString(typeRef.Namespace);
                        string name = reader.GetString(typeRef.Name);
                        if ((ns.Contains("ServerSync", StringComparison.OrdinalIgnoreCase) &&
                             name.Contains("ConfigSync", StringComparison.OrdinalIgnoreCase)) ||
                            name.Equals("ConfigSync", StringComparison.OrdinalIgnoreCase))
                        {
                            hasServerSync = true;
                            break;
                        }
                    }
                }

                return new DllInspectionResult
                {
                    DllPath = dllPath,
                    DllName = dllName,
                    Ok = true,
                    HasServerSync = hasServerSync,
                    ReferencesAssemblyValheim = refsValheim,
                    ReferencesBepInEx = refsBepInEx,
                    ReferencesHarmony = refsHarmony,
                    ReferencesJotunn = refsJotunn,
                    TargetFramework = targetFramework,
                    AssemblyVersion = asmVersion
                };
            }
            catch (Exception ex)
            {
                return new DllInspectionResult
                {
                    DllPath = dllPath,
                    DllName = dllName,
                    Ok = false,
                    ErrorMessage = ex.Message
                };
            }
        }

        /// <summary>
        /// Сравнивает два снимка (или строит актуальную ревизию, если oldSnapshot == null),
        /// сканирует DLL через PEReader и сопоставляет свежие ошибки лога с обновлёнными пакетами.
        /// </summary>
        public ModDiffReport CompareSnapshots(
            GaleSnapshot? oldSnapshot,
            GaleSnapshot newSnapshot,
            string? oldLabel,
            string? newLabel,
            string? serverBepinexDir = null,
            string? galeProfileDir = null,
            IReadOnlyList<string>? freshLogLines = null)
        {
            string resolvedServerBep = !string.IsNullOrWhiteSpace(serverBepinexDir)
                ? serverBepinexDir
                : Path.Combine(_toolsRoot, "server_bepinex");

            string resolvedGaleBep = !string.IsNullOrWhiteSpace(galeProfileDir)
                ? Path.Combine(galeProfileDir, "BepInEx")
                : !string.IsNullOrWhiteSpace(newSnapshot.ProfileDir)
                    ? Path.Combine(newSnapshot.ProfileDir, "BepInEx")
                    : "";

            // Индексируем результаты PEReader по packageId
            var auditByPkg = new Dictionary<string, DllInspectionResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in newSnapshot.Mods)
            {
                string? dllPath = ResolvePrimaryDllPath(mod, resolvedServerBep, resolvedGaleBep);
                if (!string.IsNullOrWhiteSpace(dllPath))
                    auditByPkg[mod.PackageId] = InspectDll(dllPath);
            }

            // Проверяем свежие логи через CrashDetectiveService для подсветки «Главного подозреваемого»
            CrashDiagnosisCard? crashCard = null;
            if (freshLogLines != null && freshLogLines.Count > 0)
            {
                string pluginsDir = Path.Combine(resolvedServerBep, "plugins");
                string syncReportPath = Path.Combine(_toolsRoot, "logs", "last_sync_report.json");
                var cards = CrashDetectiveService.AnalyzeLogsFromDisk(freshLogLines, pluginsDir, syncReportPath, "fresh_log");
                crashCard = cards.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.SuspectPackageId));
            }
            else
            {
                var autoSummary = CrashDetectiveService.AnalyzeServerLogs(_toolsRoot);
                crashCard = autoSummary.Cards.FirstOrDefault(c => c.IsActionable && !string.IsNullOrWhiteSpace(c.SuspectPackageId));
            }

            var oldMap = (oldSnapshot?.Mods ?? new List<GaleSnapshotMod>())
                .GroupBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var newMap = newSnapshot.Mods
                .GroupBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            bool isBaseline = oldSnapshot == null;
            var added = new List<ModDiffEntry>();
            var removed = new List<ModDiffEntry>();
            var updated = new List<ModDiffEntry>();
            var cfgChanges = new List<ModDiffEntry>();
            var allEntries = new List<ModDiffEntry>();

            foreach (var kv in newMap.OrderBy(k => k.Value.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var newMod = kv.Value;
                auditByPkg.TryGetValue(newMod.PackageId, out var audit);

                if (isBaseline)
                {
                    var entry = BuildEntry(newMod, null, "Unchanged", false, false, false, new(), new(), audit, crashCard);
                    allEntries.Add(entry);
                    continue;
                }

                if (!oldMap.TryGetValue(kv.Key, out var oldMod))
                {
                    var entry = BuildEntry(newMod, null, "Added", false, false, false,
                        FlattenSchema(newMod.CfgSchema), new(), audit, crashCard);
                    added.Add(entry);
                    allEntries.Add(entry);
                    if (entry.HasCfgChanges)
                        cfgChanges.Add(entry);
                    continue;
                }

                var (addedKeys, removedKeys) = DiffCfgSchemas(oldMod.CfgSchema, newMod.CfgSchema);
                bool versionDiff = !string.Equals(oldMod.Version ?? "", newMod.Version ?? "", StringComparison.OrdinalIgnoreCase);
                bool hashDiff = !string.IsNullOrWhiteSpace(oldMod.PrimaryDllHash) &&
                                !string.IsNullOrWhiteSpace(newMod.PrimaryDllHash) &&
                                !string.Equals(oldMod.PrimaryDllHash, newMod.PrimaryDllHash, StringComparison.OrdinalIgnoreCase);

                bool isMajor = false;
                bool isDown = false;
                if (versionDiff)
                    (isMajor, isDown) = CompareVersionsSemantic(oldMod.Version ?? "", newMod.Version ?? "");

                string kind = versionDiff ? "Updated" : hashDiff ? "HashChanged" : "Unchanged";
                var entryBuilt = BuildEntry(newMod, oldMod, kind, isMajor, isDown, hashDiff, addedKeys, removedKeys, audit, crashCard);
                allEntries.Add(entryBuilt);

                if (kind == "Updated" || kind == "HashChanged")
                    updated.Add(entryBuilt);
                if (entryBuilt.HasCfgChanges)
                    cfgChanges.Add(entryBuilt);
            }

            if (!isBaseline)
            {
                foreach (var kv in oldMap.OrderBy(k => k.Value.DisplayName, StringComparer.OrdinalIgnoreCase))
                {
                    if (!newMap.ContainsKey(kv.Key))
                    {
                        var oldMod = kv.Value;
                        var entry = BuildEntry(oldMod, oldMod, "Removed", false, false, false,
                            new(), FlattenSchema(oldMod.CfgSchema), null, crashCard);
                        removed.Add(entry);
                        allEntries.Add(entry);
                        if (entry.HasCfgChanges)
                            cfgChanges.Add(entry);
                    }
                }
            }

            // Определяем, кто стал «Главным подозреваемым» (обновлённый/добавленный пакет, упомянутый в свежей ошибке)
            string suspectPkgId = "";
            string suspectTitle = "";
            var suspectMatch = allEntries.FirstOrDefault(e => e.IsPrimarySuspect);
            if (suspectMatch != null)
            {
                suspectPkgId = suspectMatch.PackageId;
                suspectTitle = $"{suspectMatch.DisplayName} ({suspectMatch.PrimaryDll})";
            }

            return new ModDiffReport
            {
                IsSingleSnapshotBaseline = isBaseline,
                OldSnapshotLabel = oldLabel ?? (oldSnapshot?.TimestampLocal ?? "Базовая ревизия"),
                NewSnapshotLabel = newLabel ?? (newSnapshot.TimestampLocal),
                TotalMods = newSnapshot.Mods.Count,
                AddedCount = added.Count,
                RemovedCount = removed.Count,
                UpdatedCount = updated.Count(u => u.ChangeKind == "Updated"),
                MajorBumpCount = updated.Count(u => u.IsMajorBump),
                HashOnlyChangedCount = updated.Count(u => u.ChangeKind == "HashChanged"),
                CfgChangedCount = cfgChanges.Count,
                ServerSyncCount = auditByPkg.Values.Count(a => a.HasServerSync),
                PrimarySuspectPackageId = suspectPkgId,
                PrimarySuspectTitleRu = suspectTitle,
                LatestCrashCard = crashCard,
                Added = added,
                Removed = removed,
                Updated = updated,
                CfgChanges = cfgChanges,
                AllEntries = allEntries,
                DllAudits = auditByPkg.Values.OrderBy(a => a.DllName, StringComparer.OrdinalIgnoreCase).ToList()
            };
        }

        private static ModDiffEntry BuildEntry(
            GaleSnapshotMod mod,
            GaleSnapshotMod? oldMod,
            string changeKind,
            bool isMajor,
            bool isDowngrade,
            bool hashChanged,
            List<string> addedCfg,
            List<string> removedCfg,
            DllInspectionResult? audit,
            CrashDiagnosisCard? crashCard)
        {
            bool changedRecently = changeKind == "Added" || changeKind == "Updated" || changeKind == "HashChanged";
            bool matchesCrash = crashCard != null &&
                                !string.IsNullOrWhiteSpace(crashCard.SuspectPackageId) &&
                                string.Equals(crashCard.SuspectPackageId, mod.PackageId, StringComparison.OrdinalIgnoreCase);

            bool isPrimarySuspect = matchesCrash && changedRecently;
            string suspectReason = "";
            if (isPrimarySuspect && crashCard != null)
            {
                suspectReason = $"Недавно изменён и упомянут в сбое: {crashCard.TitleRu}";
            }
            else if (matchesCrash && crashCard != null)
            {
                suspectReason = $"Упомянут в свежем логе: {crashCard.TitleRu}";
            }

            return new ModDiffEntry
            {
                PackageId = mod.PackageId,
                DisplayName = string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.PackageId : mod.DisplayName,
                Author = mod.Author,
                Source = mod.Source,
                Scope = mod.Scope,
                ChangeKind = changeKind,
                OldVersion = oldMod?.Version ?? "",
                NewVersion = mod.Version ?? "",
                IsMajorBump = isMajor,
                IsDowngrade = isDowngrade,
                HashChanged = hashChanged,
                HasServerSync = audit?.HasServerSync ?? false,
                ReferencesAssemblyValheim = audit?.ReferencesAssemblyValheim ?? false,
                TargetFramework = audit?.TargetFramework ?? "",
                PrimaryDll = !string.IsNullOrWhiteSpace(mod.PrimaryDll) ? mod.PrimaryDll : (audit?.DllName ?? ""),
                ConfigFileName = mod.ConfigFileName ?? "",
                IsPrimarySuspect = isPrimarySuspect,
                SuspectReasonRu = suspectReason,
                AddedCfgKeys = addedCfg,
                RemovedCfgKeys = removedCfg,
                DllAudit = audit
            };
        }

        private static string? ResolvePrimaryDllPath(GaleSnapshotMod mod, string serverBepinexDir, string galeBepinexDir)
        {
            string[] roots = { serverBepinexDir, galeBepinexDir };
            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                foreach (string sub in new[] { "plugins", "patchers" })
                {
                    string pkgDir = Path.Combine(root, sub, mod.PackageId);
                    if (!Directory.Exists(pkgDir))
                        continue;

                    if (!string.IsNullOrWhiteSpace(mod.PrimaryDll))
                    {
                        try
                        {
                            var match = Directory.GetFiles(pkgDir, mod.PrimaryDll, SearchOption.AllDirectories).FirstOrDefault();
                            if (match != null)
                                return match;
                        }
                        catch { }
                    }

                    try
                    {
                        var anyDll = Directory.GetFiles(pkgDir, "*.dll", SearchOption.AllDirectories)
                            .Where(f => !f.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(f => new FileInfo(f).Length)
                            .FirstOrDefault();
                        if (anyDll != null)
                            return anyDll;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static (bool IsMajorBump, bool IsDowngrade) CompareVersionsSemantic(string oldVer, string newVer)
        {
            var oldMatch = RxNumericVersion.Match(oldVer);
            var newMatch = RxNumericVersion.Match(newVer);
            if (!oldMatch.Success || !newMatch.Success)
                return (false, false);

            var oldParts = oldMatch.Value.Split('.').Select(p => int.TryParse(p, out int v) ? v : 0).ToArray();
            var newParts = newMatch.Value.Split('.').Select(p => int.TryParse(p, out int v) ? v : 0).ToArray();

            int len = Math.Max(oldParts.Length, newParts.Length);
            for (int i = 0; i < len; i++)
            {
                int o = i < oldParts.Length ? oldParts[i] : 0;
                int n = i < newParts.Length ? newParts[i] : 0;
                if (n != o)
                {
                    bool isDown = n < o;
                    bool isMajor = i == 0 && n > o;
                    return (isMajor, isDown);
                }
            }
            return (false, false);
        }

        private static (List<string> Added, List<string> Removed) DiffCfgSchemas(
            Dictionary<string, List<string>>? oldSchema,
            Dictionary<string, List<string>>? newSchema)
        {
            var oldSet = new HashSet<string>(FlattenSchema(oldSchema), StringComparer.OrdinalIgnoreCase);
            var newSet = new HashSet<string>(FlattenSchema(newSchema), StringComparer.OrdinalIgnoreCase);

            var added = newSet.Except(oldSet, StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            var removed = oldSet.Except(newSet, StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            return (added, removed);
        }

        private static List<string> FlattenSchema(Dictionary<string, List<string>>? schema)
        {
            var list = new List<string>();
            if (schema == null)
                return list;

            foreach (var kv in schema)
            {
                if (kv.Value == null)
                    continue;
                foreach (string key in kv.Value)
                    list.Add($"[{kv.Key}] {key}");
            }
            return list;
        }

        private void TryAddDescriptor(List<GaleSnapshotDescriptor> target, string filePath, bool isLatest, bool isPrevious)
        {
            var snap = LoadSnapshot(filePath);
            if (snap == null)
                return;

            string fileName = Path.GetFileName(filePath);
            int modsCount = snap.ModCount > 0 ? snap.ModCount : snap.Mods.Count;
            DateTime tsValue;
            if (!DateTime.TryParse(snap.TimestampLocal, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out tsValue) &&
                !DateTime.TryParse(snap.TimestampUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out tsValue))
            {
                tsValue = File.GetLastWriteTime(filePath);
            }
            else if (tsValue.Kind == DateTimeKind.Utc)
            {
                tsValue = tsValue.ToLocalTime();
            }

            string tsRaw = string.IsNullOrWhiteSpace(snap.TimestampLocal)
                ? tsValue.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                : snap.TimestampLocal;

            string displayLabel = isLatest
                ? $"{tsValue:dd.MM} в {tsValue:HH:mm} ({modsCount} модов - текущий)"
                : $"{tsValue:dd.MM} в {tsValue:HH:mm} ({modsCount} модов)";

            target.Add(new GaleSnapshotDescriptor
            {
                FilePath = filePath,
                FileName = fileName,
                TimestampLocal = tsRaw,
                ModCount = modsCount,
                IsLatest = isLatest,
                IsPrevious = isPrevious,
                DisplayLabel = displayLabel
            });
        }

        private static string GetAttributeTypeName(MetadataReader reader, EntityHandle ctorHandle)
        {
            if (ctorHandle.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)ctorHandle);
                if (mr.Parent.Kind == HandleKind.TypeReference)
                {
                    var tr = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
                    return $"{reader.GetString(tr.Namespace)}.{reader.GetString(tr.Name)}";
                }
                if (mr.Parent.Kind == HandleKind.TypeDefinition)
                {
                    var td = reader.GetTypeDefinition((TypeDefinitionHandle)mr.Parent);
                    return $"{reader.GetString(td.Namespace)}.{reader.GetString(td.Name)}";
                }
            }
            else if (ctorHandle.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
                var td = reader.GetTypeDefinition(md.GetDeclaringType());
                return $"{reader.GetString(td.Namespace)}.{reader.GetString(td.Name)}";
            }
            return "";
        }

        private static string? ReadFirstStringAttributeArg(MetadataReader reader, BlobHandle valueHandle)
        {
            try
            {
                var blob = reader.GetBlobReader(valueHandle);
                if (blob.RemainingBytes < 4)
                    return null;
                ushort prolog = blob.ReadUInt16();
                if (prolog != 0x0001)
                    return null;
                return blob.ReadSerializedString();
            }
            catch
            {
                return null;
            }
        }

        private static string ShortenTargetFramework(string raw)
        {
            // Примеры: ".NETFramework,Version=v4.7.2" -> "net472", ".NETStandard,Version=v2.0" -> "netstandard2.0"
            if (raw.StartsWith(".NETFramework,Version=v", StringComparison.OrdinalIgnoreCase))
            {
                string ver = raw[".NETFramework,Version=v".Length..].Replace(".", "");
                return "net" + ver;
            }
            if (raw.StartsWith(".NETStandard,Version=v", StringComparison.OrdinalIgnoreCase))
                return "netstandard" + raw[".NETStandard,Version=v".Length..];
            if (raw.StartsWith(".NETCoreApp,Version=v", StringComparison.OrdinalIgnoreCase))
                return "net" + raw[".NETCoreApp,Version=v".Length..];
            return raw;
        }
    }
}
