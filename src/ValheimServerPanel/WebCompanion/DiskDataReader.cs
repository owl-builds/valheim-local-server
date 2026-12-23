using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValheimServerPanel.WebCompanion;

public sealed class DiskDataReader
{
    private const int MaxLogTailBytes = 256 * 1024;
    private static readonly Regex PasswordArgRegex = new(
        @"(-password\s+)(""[^""]*""|\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _projectRoot;

    public DiskDataReader(string projectRoot)
    {
        _projectRoot = projectRoot;
    }

    public DiskServerConfig ReadServerConfig()
    {
        var result = new DiskServerConfig();
        var path = Path.Combine(_projectRoot, "server_config.json");
        if (!File.Exists(path))
        {
            return result;
        }

        try
        {
            var json = ReadTextShared(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            result.ServerName = GetString(root, "ServerName", result.ServerName);
            result.WorldName = GetString(root, "WorldName", result.WorldName);
            result.Port = GetInt(root, "Port", result.Port);
            result.Public = GetInt(root, "Public", result.Public);
            // Пароль проверяется только на наличие и никогда не сохраняется в памяти
            result.HasPassword = !string.IsNullOrWhiteSpace(GetString(root, "Password", string.Empty));
            result.BackupIntervalMinutes = Math.Max(0, GetInt(root, "BackupIntervalMinutes", result.BackupIntervalMinutes));
            result.BackupMaxKeep = Math.Max(1, GetInt(root, "BackupMaxKeep", result.BackupMaxKeep));
            result.SaveIntervalMinutes = Math.Max(0, GetInt(root, "SaveIntervalMinutes", result.SaveIntervalMinutes));
            result.RamBudgetGb = Math.Max(2, GetInt(root, "RamBudgetGb", result.RamBudgetGb));
            result.WorldPreset = GetString(root, "WorldPreset", string.Empty);
            result.ModifierCombat = GetString(root, "ModifierCombat", string.Empty);
            result.ModifierDeathPenalty = GetString(root, "ModifierDeathPenalty", string.Empty);
            result.ModifierResources = GetString(root, "ModifierResources", string.Empty);
            result.ModifierRaids = GetString(root, "ModifierRaids", string.Empty);
            result.ModifierPortals = GetString(root, "ModifierPortals", string.Empty);

            if (root.TryGetProperty("ForceClientOnlyMods", out var forceArr) && forceArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in forceArr.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var v = el.GetString();
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            result.ForceClientOnlyMods.Add(v.Trim());
                        }
                    }
                }
            }
        }
        catch
        {
            // При битом или занятом файле возвращаем безопасные значения по умолчанию
        }

        return result;
    }

    public PublicModsResponse ReadModsReport()
    {
        var response = new PublicModsResponse { Ok = true, Available = false };
        var path = Path.Combine(_projectRoot, "logs", "last_sync_report.json");
        if (!File.Exists(path))
        {
            return response;
        }

        try
        {
            var json = ReadTextShared(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            response.Available = true;
            response.TimestampLocal = GetString(root, "timestampLocal", string.Empty);
            response.TimestampUtc = GetString(root, "timestampUtc", string.Empty);

            int disabledCount = 0;
            if (root.TryGetProperty("disabled", out var disabledEl) && disabledEl.ValueKind == JsonValueKind.Array)
            {
                disabledCount = disabledEl.GetArrayLength();
            }

            if (root.TryGetProperty("mods", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var modEl in modsEl.EnumerateArray())
                {
                    if (modEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var isInternal = GetBool(modEl, "isInternalBridge");
                    var packageId = GetString(modEl, "packageId", string.Empty);
                    var fullName = GetString(modEl, "fullName", string.Empty);
                    var displayName = GetString(modEl, "displayName", packageId);

                    // Скрываем внутренний плагин-мост от друзей
                    if (isInternal ||
                        packageId.Contains("_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase) ||
                        fullName.Contains("_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase) ||
                        displayName.Contains("_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var issueMsg = GetString(modEl, "issueMessage", string.Empty);
                    bool hasWarning = !string.IsNullOrWhiteSpace(issueMsg);

                    var item = new PublicModItem
                    {
                        DisplayName = displayName,
                        Author = GetString(modEl, "author", string.Empty),
                        PackageId = packageId,
                        Version = GetString(modEl, "version", string.Empty),
                        Source = GetString(modEl, "source", string.Empty),
                        Scope = GetString(modEl, "scope", string.Empty),
                        ServerAction = GetString(modEl, "serverAction", string.Empty),
                        HasWarning = hasWarning,
                        HasConfigFile = GetBool(modEl, "hasConfigFile")
                    };

                    response.Mods.Add(item);
                }
            }

            response.Mods = response.Mods
                .OrderBy(m => m.ServerAction.Equals("SkippedClient", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int serverCount = response.Mods.Count(m => m.ServerAction.Equals("Installed", StringComparison.OrdinalIgnoreCase));
            int clientCount = response.Mods.Count(m => m.ServerAction.Equals("SkippedClient", StringComparison.OrdinalIgnoreCase));
            int issueCount = response.Mods.Count(m => m.HasWarning);

            response.IssueCount = issueCount;
            response.Counts = new PublicModCounts
            {
                Total = response.Mods.Count,
                Server = serverCount,
                Client = clientCount,
                Issues = issueCount,
                Disabled = disabledCount
            };
        }
        catch
        {
            response.Available = false;
            response.Mods.Clear();
        }

        return response;
    }

    public PublicBackupsResponse ReadBackups(DiskServerConfig config)
    {
        var response = new PublicBackupsResponse
        {
            Ok = true,
            Available = false,
            MaxKeep = config.BackupMaxKeep,
            IntervalMinutes = config.BackupIntervalMinutes
        };

        var dir = Path.Combine(_projectRoot, "backups");
        if (!Directory.Exists(dir))
        {
            return response;
        }

        try
        {
            var files = new DirectoryInfo(dir)
                .EnumerateFiles("*.zip", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            response.Available = true;
            foreach (var file in files)
            {
                // Отдаём только имя файла без полного локального пути Windows
                response.Backups.Add(new PublicBackupItem
                {
                    FileName = file.Name,
                    Type = DetectBackupType(file.Name),
                    SizeBytes = file.Length,
                    CreatedUtc = file.LastWriteTimeUtc.ToString("O"),
                    CreatedLocal = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                });
                response.TotalSizeBytes += file.Length;
            }

            response.TotalCount = response.Backups.Count;
        }
        catch
        {
            response.Available = false;
        }

        return response;
    }

    public AdminLogsResponse ReadLogTail(string source, int lines, string? secretToMask)
    {
        lines = Math.Clamp(lines, 10, 500);
        string? path = ResolveLogPath(source);
        var response = new AdminLogsResponse
        {
            Ok = true,
            Source = source,
            Mode = "offline",
            UpdatedUtc = DateTime.UtcNow.ToString("O")
        };

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            response.FileExists = false;
            return response;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            response.FileExists = true;
            response.FileSizeBytes = fs.Length;

            long offset = Math.Max(0, fs.Length - MaxLogTailBytes);
            fs.Seek(offset, SeekOrigin.Begin);

            int toRead = (int)(fs.Length - offset);
            var buffer = new byte[toRead];
            int totalRead = 0;
            while (totalRead < toRead)
            {
                int n = fs.Read(buffer, totalRead, toRead - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, totalRead);
            var rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var startIdx = (offset > 0 && rawLines.Length > 1) ? 1 : 0;

            var filtered = new List<string>(rawLines.Length);
            for (int i = startIdx; i < rawLines.Length; i++)
            {
                var line = rawLines[i];
                if (i == rawLines.Length - 1 && line.Length == 0)
                {
                    continue;
                }

                filtered.Add(MaskSecrets(line, secretToMask));
            }

            if (filtered.Count > lines)
            {
                filtered = filtered.GetRange(filtered.Count - lines, lines);
            }

            response.Lines = filtered;
        }
        catch
        {
            response.FileExists = false;
        }

        return response;
    }

    public BridgeEndpointInfo? ReadBridgeEndpoint()
    {
        var path = Path.Combine(_projectRoot, ".cache", "bridge_endpoint.json");
        if (!File.Exists(path))
        {
            return null;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var json = ReadTextShared(path);
                var info = JsonSerializer.Deserialize<BridgeEndpointInfo>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (info == null || info.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(info.Token))
                {
                    return null;
                }

                // Защита от подмены хоста: разрешаем строго loopback
                if (!string.Equals(info.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(info.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return info;
            }
            catch
            {
                if (attempt == 0)
                {
                    Thread.Sleep(50);
                }
            }
        }

        return null;
    }

    private string? ResolveLogPath(string source)
    {
        if (source == "server")
        {
            var candidates = new[]
            {
                Path.Combine(_projectRoot, "logs", "server_stdout.log"),
                Path.Combine(_projectRoot, "logs", "server.log")
            };
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        if (source == "bepinex")
        {
            var candidates = new[]
            {
                Path.Combine(_projectRoot, "server_bepinex", "BepInEx", "LogOutput.log"),
                Path.Combine(_projectRoot, "server_bepinex", "LogOutput.log")
            };
            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }

        return null;
    }

    private static string DetectBackupType(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("_prerestore")) return "prerestore";
        if (lower.Contains("_prestart")) return "prestart";
        if (lower.Contains("_prestop")) return "prestop";
        if (lower.Contains("_manual")) return "manual";
        if (lower.Contains("_auto")) return "auto";
        return "backup";
    }

    private static string MaskSecrets(string line, string? bridgeToken)
    {
        var masked = PasswordArgRegex.Replace(line, "$1***");
        if (!string.IsNullOrEmpty(bridgeToken) && masked.Contains(bridgeToken, StringComparison.Ordinal))
        {
            masked = masked.Replace(bridgeToken, "***", StringComparison.Ordinal);
        }

        return masked;
    }

    private static string ReadTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string GetString(JsonElement el, string prop, string fallback)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
        {
            return val.GetString() ?? fallback;
        }
        return fallback;
    }

    private static int GetInt(JsonElement el, string prop, int fallback)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n))
        {
            return n;
        }
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.True;
    }
}
