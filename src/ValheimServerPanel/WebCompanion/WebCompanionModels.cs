using System.Text.Json.Serialization;

namespace ValheimServerPanel.WebCompanion;

/// <summary>
/// Настройки встроенного веб-пульта, хранящиеся в отдельном файле web_companion_config.json.
/// </summary>
public sealed class WebCompanionConfig
{
    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = 8088;
    public string BindMode { get; set; } = "auto";
    public bool AutoStartWithServer { get; set; } = false;

    /// <summary>
    /// Хэш PIN-кода администратора в формате pbkdf2-sha256$100000$&lt;saltB64&gt;$&lt;hashB64&gt;.
    /// Открытый PIN никогда не сохраняется на диск.
    /// </summary>
    public string AdminPinHash { get; set; } = string.Empty;
}

public sealed class HealthResponse
{
    public bool Ok { get; set; } = true;
    public string Mode { get; set; } = "offline";
    public string Version { get; set; } = "2.1.0";
    public string UpdatedUtc { get; set; } = string.Empty;
}

public sealed class PublicStatusResponse
{
    public bool Ok { get; set; } = true;
    public string Mode { get; set; } = "offline";
    public bool BridgeConnected { get; set; }
    public string ServerState { get; set; } = "offline";
    public string UpdatedUtc { get; set; } = string.Empty;
    public PublicServerInfo Server { get; set; } = new();
    public PublicWorldInfo World { get; set; } = new();
    public PublicMetricsInfo Metrics { get; set; } = new();
    public PublicPlayersInfo Players { get; set; } = new();
    public PublicNetworkInfo Network { get; set; } = new();
    public PublicSummaryInfo Summary { get; set; } = new();
    public int HistoryIntervalSec { get; set; } = 60;
    public List<MetricPoint> History { get; set; } = new();
}

public sealed class PublicServerInfo
{
    public string Name { get; set; } = "MyValheimServer";
    public string WorldName { get; set; } = "MyWorld";
    public int Port { get; set; } = 2456;
    public bool IsPublic { get; set; }
    public bool HasPassword { get; set; }
    public string ValheimVersion { get; set; } = "1.0.32";
    public long UptimeSec { get; set; }
    public bool WorldOpen { get; set; }
    public bool IsSaving { get; set; }
    public int SaveIntervalMinutes { get; set; } = 30;
    public int BackupIntervalMinutes { get; set; } = 60;
    public int RamBudgetGb { get; set; } = 6;
}

public sealed class PublicWorldInfo
{
    public int Day { get; set; }
    public double DayFraction { get; set; }
    public string GameTime { get; set; } = "00:00";
    public bool IsDay { get; set; } = true;
    public bool IsNight { get; set; }
    public string Environment { get; set; } = "Clear";
    public string ActiveEvent { get; set; } = string.Empty;
    public string Preset { get; set; } = string.Empty;
    public PublicWorldModifiers Modifiers { get; set; } = new();
}

public sealed class PublicWorldModifiers
{
    public string Combat { get; set; } = string.Empty;
    public string DeathPenalty { get; set; } = string.Empty;
    public string Resources { get; set; } = string.Empty;
    public string Raids { get; set; } = string.Empty;
    public string Portals { get; set; } = string.Empty;
}

public sealed class PublicMetricsInfo
{
    public double TickRate { get; set; }
    public double TickTimeMs { get; set; }
    public double MaxTickTimeMs { get; set; }
    public int TickTarget { get; set; } = 50;
    public double CpuPercent { get; set; }
    public double RamUsedMb { get; set; }
    public double RamBudgetMb { get; set; } = 6144;
}

public sealed class PublicPlayersInfo
{
    public int Count { get; set; }
    public int MaxPlayers { get; set; } = 10;
    public List<PublicPlayerDto> List { get; set; } = new();
}

// Строго 4 поля для публичного списка игроков (без endpoint, hostName, uid, playerId)
public sealed class PublicPlayerDto
{
    public string Name { get; set; } = string.Empty;
    public int Ping { get; set; }
    public bool IsAdmin { get; set; }
    public bool IsReady { get; set; } = true;
}

public sealed class PublicNetworkInfo
{
    public string ZeroTierIp { get; set; } = string.Empty;
    public string ZeroTierInterfaceName { get; set; } = string.Empty;
    public string LanIp { get; set; } = string.Empty;
    public string RecommendedConnectHost { get; set; } = "127.0.0.1";
    public string ConnectAddress { get; set; } = "127.0.0.1:2456";
    public string WebUrlZeroTier { get; set; } = string.Empty;
    public string WebUrlLan { get; set; } = string.Empty;
}

public sealed class PublicSummaryInfo
{
    public int ModsTotal { get; set; }
    public int ModsServer { get; set; }
    public int ModsClient { get; set; }
    public int ModsIssues { get; set; }
    public int BackupsCount { get; set; }
    public string LastBackupUtc { get; set; } = string.Empty;
    public string LastBackupLocal { get; set; } = string.Empty;
    public string LastSyncLocal { get; set; } = string.Empty;
}

public sealed class MetricPoint
{
    public string TsUtc { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double TickRate { get; set; }
    public double RamUsedMb { get; set; }
    public double CpuPercent { get; set; }
    public int PlayerCount { get; set; }
}

public sealed class PublicModsResponse
{
    public bool Ok { get; set; } = true;
    public bool Available { get; set; }
    public string TimestampLocal { get; set; } = string.Empty;
    public string TimestampUtc { get; set; } = string.Empty;
    public int IssueCount { get; set; }
    public PublicModCounts Counts { get; set; } = new();
    public List<PublicModItem> Mods { get; set; } = new();
}

public sealed class PublicModCounts
{
    public int Total { get; set; }
    public int Server { get; set; }
    public int Client { get; set; }
    public int Issues { get; set; }
    public int Disabled { get; set; }
}

// Строго безопасные поля мода (без локальных путей и сырого текста ошибок)
public sealed class PublicModItem
{
    public string DisplayName { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string PackageId { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public string ServerAction { get; set; } = string.Empty;
    public bool HasWarning { get; set; }
    public bool HasConfigFile { get; set; }
}

public sealed class PublicBackupsResponse
{
    public bool Ok { get; set; } = true;
    public bool Available { get; set; }
    public int TotalCount { get; set; }
    public long TotalSizeBytes { get; set; }
    public int MaxKeep { get; set; } = 15;
    public int IntervalMinutes { get; set; } = 60;
    public List<PublicBackupItem> Backups { get; set; } = new();
}

public sealed class PublicBackupItem
{
    public string FileName { get; set; } = string.Empty;
    public string Type { get; set; } = "unknown";
    public long SizeBytes { get; set; }
    public string CreatedUtc { get; set; } = string.Empty;
    public string CreatedLocal { get; set; } = string.Empty;
}

public sealed class AdminLoginRequest
{
    public string? Pin { get; set; }
    public string? Password { get; set; }
}

public sealed class AdminLoginResponse
{
    public bool Ok { get; set; }
    public string? Token { get; set; }
    public string? ExpiresAtUtc { get; set; }
    public int? IdleTimeoutSec { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public bool? RateLimited { get; set; }
    public int? AttemptsRemaining { get; set; }
    public int? RetryAfterSec { get; set; }
}

public sealed class AdminLogsResponse
{
    public bool Ok { get; set; } = true;
    public string Mode { get; set; } = "offline";
    public string Source { get; set; } = "server";
    public bool FileExists { get; set; }
    public long FileSizeBytes { get; set; }
    public string UpdatedUtc { get; set; } = string.Empty;
    public List<string> Lines { get; set; } = new();
}

public sealed class AdminActionRequest
{
    public string? Action { get; set; }
    public string? Message { get; set; }
    public string? Text { get; set; }
    public string? Command { get; set; }
    public string? Target { get; set; }
    public string? Player { get; set; }
}

public sealed class AdminActionResponse
{
    public bool Ok { get; set; }
    public string Mode { get; set; } = "offline";
    public string Action { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Error { get; set; }
    public List<string> Output { get; set; } = new();
}

public sealed class ErrorResponse
{
    public bool Ok { get; set; }
    public string Error { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RateLimited { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AttemptsRemaining { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryAfterSec { get; set; }
}

// Внутренняя модель конфигурации с диска (никогда не отдаётся напрямую наружу)
public sealed class DiskServerConfig
{
    public string ServerName { get; set; } = "MyValheimServer";
    public string WorldName { get; set; } = "MyWorld";
    public int Port { get; set; } = 2456;
    public int Public { get; set; }
    public bool HasPassword { get; set; }
    public int BackupIntervalMinutes { get; set; } = 60;
    public int BackupMaxKeep { get; set; } = 15;
    public int SaveIntervalMinutes { get; set; } = 30;
    public int RamBudgetGb { get; set; } = 6;
    public string WorldPreset { get; set; } = string.Empty;
    public string ModifierCombat { get; set; } = string.Empty;
    public string ModifierDeathPenalty { get; set; } = string.Empty;
    public string ModifierResources { get; set; } = string.Empty;
    public string ModifierRaids { get; set; } = string.Empty;
    public string ModifierPortals { get; set; } = string.Empty;
    public HashSet<string> ForceClientOnlyMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

// Внутренняя модель файла .cache\bridge_endpoint.json
public sealed class BridgeEndpointInfo
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; }
    public string Token { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string Version { get; set; } = string.Empty;
    public string StartedUtc { get; set; } = string.Empty;
}

// Внутренняя модель ответа GET /status от ValheimPanelBridge
public sealed class BridgeStatusPayload
{
    public bool Ok { get; set; }
    public string State { get; set; } = string.Empty;
    public bool WorldOpen { get; set; }
    public bool IsSaving { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public int Day { get; set; }
    public double DayFraction { get; set; }
    public string GameTime { get; set; } = string.Empty;
    public bool IsDay { get; set; }
    public bool IsNight { get; set; }
    public string Environment { get; set; } = string.Empty;
    public string ActiveEvent { get; set; } = string.Empty;
    public double TickRate { get; set; }
    public double TickTimeMs { get; set; }
    public double MaxTickTimeMs { get; set; }
    public long UptimeSec { get; set; }
    public int PlayerCount { get; set; }
    public int MaxPlayers { get; set; } = 10;
    public string ValheimVersion { get; set; } = "1.0.32";
    public List<BridgePlayerPayload> Players { get; set; } = new();
}

public sealed class BridgePlayerPayload
{
    public string Name { get; set; } = string.Empty;
    public int Ping { get; set; }
    public bool IsAdmin { get; set; }
    public bool IsReady { get; set; }
}

public sealed class BridgeActionPayload
{
    public bool Ok { get; set; }
    public string? WorldName { get; set; }
    public int? SaveNumber { get; set; }
    public long DurationMs { get; set; }
    public double? ManagedBeforeMb { get; set; }
    public double? ManagedAfterMb { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    public List<string>? Output { get; set; }
}

public sealed class AuditEntry
{
    public string TsUtc { get; set; } = string.Empty;
    public string ClientIp { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public string Detail { get; set; } = string.Empty;
}
