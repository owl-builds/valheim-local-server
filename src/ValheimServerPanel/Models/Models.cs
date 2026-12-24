using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace ValheimServerPanel.Models
{
    public enum ServerStateKind
    {
        Stopped,
        SyncingMods,
        BackingUp,
        Starting,
        Online,
        Stopping
    }

    public sealed class ServerConfig
    {
        public string ServerDir { get; set; } = "";
        public string GaleProfileDir { get; set; } = "";
        public string ServerName { get; set; } = "Наш сервер Valheim";
        public string WorldName { get; set; } = "MyWorld";
        public int Port { get; set; } = 2456;
        public string Password { get; set; } = "change_me_password";
        public int Public { get; set; } = 0;
        public string ExtraArgs { get; set; } = "";
        public bool AutoRestart { get; set; } = true;
        public int BackupIntervalMinutes { get; set; } = 60;
        public int BackupMaxKeep { get; set; } = 15;
        public bool BackupOnStart { get; set; } = true;
        public bool BackupOnStop { get; set; } = true;

        // Новые поля v2
        public List<string> ForceClientOnlyMods { get; set; } = new();
        public bool AutoSyncGale { get; set; } = true;
        public bool InspectorCollapsed { get; set; } = false;
        public string CpuThreadMode { get; set; } = "auto"; // auto | reserve2 | custom
        public int CpuThreads { get; set; } = 0;
        public string ProcessPriority { get; set; } = "AboveNormal"; // Normal | AboveNormal
        public double RamBudgetGb { get; set; } = 6.0;
        public bool SmartMemoryProtection { get; set; } = true;
        public int SaveIntervalMinutes { get; set; } = 30;

        // Правила и сложность мира Valheim 1.0 (пусто = не переопределять)
        public string WorldPreset { get; set; } = "";
        public string ModifierCombat { get; set; } = "";
        public string ModifierDeathPenalty { get; set; } = "";
        public string ModifierResources { get; set; } = "";
        public string ModifierRaids { get; set; } = "";
        public string ModifierPortals { get; set; } = "";
        public int MinPlayersForRaids { get; set; } = 2;
    }

    public sealed class BridgeEndpoint
    {
        [JsonPropertyName("host")] public string Host { get; set; } = "127.0.0.1";
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("startedUtc")] public string StartedUtc { get; set; } = "";
    }

    public sealed class BridgePlayerInfo
    {
        private static readonly Brush[] AvatarPalette =
        {
            Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x2F, 0x1E))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x1D, 0x33, 0x45))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x2D, 0x23, 0x3D))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x36, 0x2B))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x24, 0x28))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x24, 0x31, 0x3D)))
        };

        private static readonly Brush[] AvatarBorderPalette =
        {
            Freeze(new SolidColorBrush(Color.FromRgb(0x8C, 0x6B, 0x35))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x6B, 0x8F))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x6D, 0x52, 0x94))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0x73, 0x54))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x8C, 0x46, 0x52))),
            Freeze(new SolidColorBrush(Color.FromRgb(0x4E, 0x69, 0x80)))
        };

        private static readonly Brush PingOkBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush PingOkBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush PingOkFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush PingNoneBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush PingNoneBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x3A)));
        private static readonly Brush PingNoneFg = Freeze(new SolidColorBrush(Color.FromRgb(0x59, 0x62, 0x73)));
        private static readonly Brush RouteDirectBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush RouteDirectBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush RouteDirectFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush RouteRelayBg = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x20, 0x12)));
        private static readonly Brush RouteRelayBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0x44, 0x1E)));
        private static readonly Brush RouteRelayFg = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC5, 0x7C)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("uid")] public long Uid { get; set; }
        [JsonPropertyName("playerId")] public long PlayerId { get; set; }
        [JsonPropertyName("hostName")] public string HostName { get; set; } = "";
        [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = "";
        [JsonPropertyName("ping")] public int Ping { get; set; } = -1;
        [JsonPropertyName("isAdmin")] public bool IsAdmin { get; set; }
        [JsonPropertyName("isReady")] public bool IsReady { get; set; }

        [JsonIgnore] public bool HasPing => Ping >= 0;
        [JsonIgnore] public string PingDisplay => Ping >= 0 ? $"{Ping} мс" : "-";
        [JsonIgnore] public string RoleDisplay => IsAdmin ? "Админ" : "Игрок";
        [JsonIgnore] public string RouteMode { get; set; } = "";
        [JsonIgnore] public bool HasRouteBadge => RouteMode is "DIRECT" or "RELAY" or "LAN";
        [JsonIgnore] public string RouteBadgeText => RouteMode;
        [JsonIgnore] public Brush RouteBadgeBackground => RouteMode == "RELAY" ? RouteRelayBg : RouteDirectBg;
        [JsonIgnore] public Brush RouteBadgeBorder => RouteMode == "RELAY" ? RouteRelayBorder : RouteDirectBorder;
        [JsonIgnore] public Brush RouteBadgeForeground => RouteMode == "RELAY" ? RouteRelayFg : RouteDirectFg;

        [JsonIgnore]
        public string AvatarInitial
        {
            get
            {
                string src = string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim();
                return char.ToUpperInvariant(src[0]).ToString();
            }
        }

        [JsonIgnore] public Brush AvatarBackground => AvatarPalette[GetStableHash(Name) % AvatarPalette.Length];
        [JsonIgnore] public Brush AvatarBorder => AvatarBorderPalette[GetStableHash(Name) % AvatarBorderPalette.Length];
        [JsonIgnore] public Brush PingBadgeBackground => HasPing ? PingOkBg : PingNoneBg;
        [JsonIgnore] public Brush PingBadgeBorder => HasPing ? PingOkBorder : PingNoneBorder;
        [JsonIgnore] public Brush PingBadgeForeground => HasPing ? PingOkFg : PingNoneFg;

        private static int GetStableHash(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            unchecked
            {
                int hash = 23;
                foreach (char ch in value)
                    hash = hash * 31 + ch;
                return Math.Abs(hash);
            }
        }
    }

    public sealed class BridgeStatusResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("state")] public string State { get; set; } = "loading";
        [JsonPropertyName("worldOpen")] public bool WorldOpen { get; set; }
        [JsonPropertyName("isSaving")] public bool IsSaving { get; set; }
        [JsonPropertyName("serverName")] public string ServerName { get; set; } = "";
        [JsonPropertyName("worldName")] public string WorldName { get; set; } = "";
        [JsonPropertyName("day")] public int Day { get; set; }
        [JsonPropertyName("dayFraction")] public float DayFraction { get; set; }
        [JsonPropertyName("gameTime")] public string GameTime { get; set; } = "--:--";
        [JsonPropertyName("isDay")] public bool IsDay { get; set; }
        [JsonPropertyName("isNight")] public bool IsNight { get; set; }
        [JsonPropertyName("environment")] public string Environment { get; set; } = "";
        [JsonPropertyName("activeEvent")] public string ActiveEvent { get; set; } = "";
        [JsonPropertyName("tickRate")] public double TickRate { get; set; }
        [JsonPropertyName("tickTimeMs")] public double TickTimeMs { get; set; }
        [JsonPropertyName("maxTickTimeMs")] public double MaxTickTimeMs { get; set; }
        [JsonPropertyName("uptimeSec")] public double UptimeSec { get; set; }
        [JsonPropertyName("playerCount")] public int PlayerCount { get; set; }
        [JsonPropertyName("maxPlayers")] public int MaxPlayers { get; set; } = 10;
        [JsonPropertyName("players")] public List<BridgePlayerInfo> Players { get; set; } = new();
        [JsonPropertyName("valheimVersion")] public string ValheimVersion { get; set; } = "";
        [JsonPropertyName("bridgeVersion")] public string BridgeVersion { get; set; } = "";
        [JsonPropertyName("prefabGuardTripped")] public bool PrefabGuardTripped { get; set; }
        [JsonPropertyName("missingPrefabsCount")] public int MissingPrefabsCount { get; set; }
        [JsonPropertyName("missingPluginsCount")] public int MissingPluginsCount { get; set; }
        [JsonPropertyName("rescueCardsCount")] public int RescueCardsCount { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeSaveResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("worldName")] public string WorldName { get; set; } = "";
        [JsonPropertyName("saveNumber")] public long SaveNumber { get; set; }
        [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
        [JsonPropertyName("blockedByPrefabGuard")] public bool BlockedByPrefabGuard { get; set; }
        [JsonPropertyName("missingPrefabsCount")] public int MissingPrefabsCount { get; set; }
        [JsonPropertyName("forced")] public bool Forced { get; set; }
        [JsonPropertyName("message")] public string Message { get; set; } = "";
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeMissingPluginInfo
    {
        [JsonPropertyName("guid")] public string Guid { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
    }

    public sealed class BridgePrefabAuditResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("guardStatus")] public string GuardStatus { get; set; } = "";
        [JsonPropertyName("guardTripped")] public bool GuardTripped { get; set; }
        [JsonPropertyName("worldName")] public string WorldName { get; set; } = "";
        [JsonPropertyName("totalPrefabs")] public int TotalPrefabs { get; set; }
        [JsonPropertyName("baselinePrefabs")] public int BaselinePrefabs { get; set; }
        [JsonPropertyName("missingPrefabsCount")] public int MissingPrefabsCount { get; set; }
        [JsonPropertyName("missingPluginsCount")] public int MissingPluginsCount { get; set; }
        [JsonPropertyName("missingPlugins")] public List<BridgeMissingPluginInfo> MissingPlugins { get; set; } = new();
        [JsonPropertyName("missingPrefabSamples")] public List<string> MissingPrefabSamples { get; set; } = new();
        [JsonPropertyName("lockFilePath")] public string LockFilePath { get; set; } = "";
        [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = "";
        [JsonPropertyName("message")] public string Message { get; set; } = "";
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeRescueCard
    {
        private static readonly Brush SavedBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush SavedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush SavedFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush InfoBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush InfoBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x3A)));
        private static readonly Brush InfoFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        [JsonPropertyName("timestampUtc")] public string TimestampUtc { get; set; } = "";
        [JsonPropertyName("playerName")] public string PlayerName { get; set; } = "";
        [JsonPropertyName("peerUid")] public long PeerUid { get; set; }
        [JsonPropertyName("x")] public double X { get; set; }
        [JsonPropertyName("y")] public double Y { get; set; }
        [JsonPropertyName("z")] public double Z { get; set; }
        [JsonPropertyName("biome")] public string Biome { get; set; } = "";
        [JsonPropertyName("activeEvent")] public string ActiveEvent { get; set; } = "";
        [JsonPropertyName("triggeredEmergencySave")] public bool TriggeredEmergencySave { get; set; }

        [JsonIgnore]
        public string TimeLocalDisplay
        {
            get
            {
                if (DateTime.TryParse(TimestampUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                    return dt.ToLocalTime().ToString("dd.MM HH:mm:ss");
                return TimestampUtc;
            }
        }

        [JsonIgnore] public string CoordsDisplay => $"X: {X:0.0}, Z: {Z:0.0}";
        [JsonIgnore] public string BiomeDisplay => string.IsNullOrWhiteSpace(Biome) ? "Неизвестно" : Biome;
        [JsonIgnore] public string EventDisplay => string.IsNullOrWhiteSpace(ActiveEvent) ? "-" : ActiveEvent;
        [JsonIgnore] public string SaveBadgeText => TriggeredEmergencySave ? "Спас-сейв" : "Зафиксировано";
        [JsonIgnore] public Brush SaveBadgeBg => TriggeredEmergencySave ? SavedBg : InfoBg;
        [JsonIgnore] public Brush SaveBadgeBorder => TriggeredEmergencySave ? SavedBorder : InfoBorder;
        [JsonIgnore] public Brush SaveBadgeFg => TriggeredEmergencySave ? SavedFg : InfoFg;
    }

    public sealed class BridgeRescueCardsResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("count")] public int Count { get; set; }
        [JsonPropertyName("totalStored")] public int TotalStored { get; set; }
        [JsonPropertyName("cards")] public List<BridgeRescueCard> Cards { get; set; } = new();
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeGcResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
        [JsonPropertyName("managedBeforeMb")] public double ManagedBeforeMb { get; set; }
        [JsonPropertyName("managedAfterMb")] public double ManagedAfterMb { get; set; }
        [JsonPropertyName("message")] public string Message { get; set; } = "";
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeCommandResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("command")] public string Command { get; set; } = "";
        [JsonPropertyName("output")] public List<string> Output { get; set; } = new();
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class ChroniclePlayerEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("totalOnlineSeconds")] public double TotalOnlineSeconds { get; set; }
        [JsonPropertyName("sessionsCount")] public int SessionsCount { get; set; }
        [JsonPropertyName("lastSeenUtc")] public string LastSeenUtc { get; set; } = "";
        [JsonPropertyName("isOnline")] public bool IsOnline { get; set; }
    }

    public sealed class ChronicleWorldCounts
    {
        [JsonPropertyName("builtPieces")] public int BuiltPieces { get; set; }
        [JsonPropertyName("containers")] public int Containers { get; set; }
        [JsonPropertyName("portals")] public int Portals { get; set; }
        [JsonPropertyName("ships")] public int Ships { get; set; }
        [JsonPropertyName("plants")] public int Plants { get; set; }
        [JsonPropertyName("totalObjects")] public int TotalObjects { get; set; }
    }

    public sealed class ChronicleDeltas
    {
        [JsonPropertyName("builtPiecesDelta")] public int BuiltPiecesDelta { get; set; }
        [JsonPropertyName("containersDelta")] public int ContainersDelta { get; set; }
        [JsonPropertyName("portalsDelta")] public int PortalsDelta { get; set; }
        [JsonPropertyName("shipsDelta")] public int ShipsDelta { get; set; }
        [JsonPropertyName("plantsDelta")] public int PlantsDelta { get; set; }
        [JsonPropertyName("totalObjectsDelta")] public int TotalObjectsDelta { get; set; }
    }

    public sealed class ChronicleSnapshot
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("bridgeVersion")] public string BridgeVersion { get; set; } = "";
        [JsonPropertyName("localDate")] public string LocalDate { get; set; } = "";
        [JsonPropertyName("startedAtLocalIso")] public string StartedAtLocalIso { get; set; } = "";
        [JsonPropertyName("updatedAtUtc")] public string UpdatedAtUtc { get; set; } = "";
        [JsonPropertyName("worldName")] public string WorldName { get; set; } = "";
        [JsonPropertyName("serverName")] public string ServerName { get; set; } = "";
        [JsonPropertyName("gameDayStart")] public int GameDayStart { get; set; }
        [JsonPropertyName("gameDayCurrent")] public int GameDayCurrent { get; set; }
        [JsonPropertyName("gameDaysPassed")] public int GameDaysPassed { get; set; }
        [JsonPropertyName("isDay")] public bool IsDay { get; set; }
        [JsonPropertyName("isNight")] public bool IsNight { get; set; }
        [JsonPropertyName("timeOfDay")] public string TimeOfDay { get; set; } = "";
        [JsonPropertyName("peakOnlineCount")] public int PeakOnlineCount { get; set; }
        [JsonPropertyName("peakOnlineLocalTime")] public string PeakOnlineLocalTime { get; set; } = "";
        [JsonPropertyName("currentOnlineCount")] public int CurrentOnlineCount { get; set; }
        [JsonPropertyName("maxPlayers")] public int MaxPlayers { get; set; }
        [JsonPropertyName("players")] public List<ChroniclePlayerEntry> Players { get; set; } = new();
        [JsonPropertyName("worldCounts")] public ChronicleWorldCounts WorldCounts { get; set; } = new();
        [JsonPropertyName("baselineCounts")] public ChronicleWorldCounts BaselineCounts { get; set; } = new();
        [JsonPropertyName("deltas")] public ChronicleDeltas Deltas { get; set; } = new();
        [JsonPropertyName("raidsCount")] public int RaidsCount { get; set; }
        [JsonPropertyName("raidsList")] public List<string> RaidsList { get; set; } = new();
        [JsonPropertyName("raidKeys")] public List<string> RaidKeys { get; set; } = new();
        [JsonPropertyName("totalDeaths")] public int TotalDeaths { get; set; }
        [JsonPropertyName("deathsByPlayer")] public Dictionary<string, int> DeathsByPlayer { get; set; } = new();
        [JsonPropertyName("newBossesDefeated")] public List<string> NewBossesDefeated { get; set; } = new();
        [JsonPropertyName("newBossKeys")] public List<string> NewBossKeys { get; set; } = new();
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class BridgeChronicleRolloverResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("rolloverCompleted")] public bool RolloverCompleted { get; set; }
        [JsonPropertyName("summary")] public ChronicleSnapshot? Summary { get; set; }
        [JsonPropertyName("nextLocalDate")] public string NextLocalDate { get; set; } = "";
        [JsonPropertyName("nextStartedAtLocalIso")] public string NextStartedAtLocalIso { get; set; } = "";
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    public sealed class LogLineItem
    {
        public string Level { get; init; } = "Info";
        public string Source { get; init; } = "";
        public string Text { get; init; } = "";
        public string Timestamp { get; init; } = "";
        public string Tag { get; init; } = "";
        public string Message { get; init; } = "";
        public Brush TagBrush { get; init; } = Brushes.Gray;
        public Brush MessageBrush { get; init; } = Brushes.LightGray;
        public bool IsTechnicalNoise { get; init; }
    }

    public sealed class SlashCommandSuggestion
    {
        public string Command { get; init; } = "";
        public string Description { get; init; } = "";
    }

    public sealed class RecentPlayerEntry
    {
        public string Name { get; set; } = "";
        public string SteamId { get; set; } = "";
        public string LastSeen { get; set; } = "";
        public string Note { get; set; } = "";
        public string DisplayLabel => string.IsNullOrWhiteSpace(SteamId) ? Name : $"{Name} ({SteamId})";
    }

    public sealed class PlayerJournalEntry
    {
        private static readonly Brush OnlineBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush OnlineBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush OnlineFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));

        private static readonly Brush OfflineBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush OfflineBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x3A)));
        private static readonly Brush OfflineFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));

        private static readonly Brush AdminBg = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xC9, 0x9A, 0x49)));
        private static readonly Brush AdminBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xC9, 0x9A, 0x49)));
        private static readonly Brush AdminFg = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xAD, 0x5E)));

        private static readonly Brush BanBg = Freeze(new SolidColorBrush(Color.FromRgb(0x29, 0x13, 0x16)));
        private static readonly Brush BanBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x59, 0x24, 0x2A)));
        private static readonly Brush BanFg = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

        private static readonly Brush RouteDirectBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush RouteDirectBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush RouteDirectFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush RouteRelayBg = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x20, 0x12)));
        private static readonly Brush RouteRelayBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0x44, 0x1E)));
        private static readonly Brush RouteRelayFg = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC5, 0x7C)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public string Name { get; set; } = "";
        public string SteamId { get; set; } = "";
        public bool IsOnline { get; set; }
        public int Ping { get; set; } = -1;
        public string LastSeen { get; set; } = "";
        public bool IsAdmin { get; set; }
        public bool IsBanned { get; set; }
        public bool IsPermitted { get; set; }
        public string RouteMode { get; set; } = "";

        public bool HasRouteBadge => IsOnline && RouteMode is "DIRECT" or "RELAY" or "LAN";
        public string RouteBadgeText => RouteMode;
        public Brush RouteBadgeBackground => RouteMode == "RELAY" ? RouteRelayBg : RouteDirectBg;
        public Brush RouteBadgeBorder => RouteMode == "RELAY" ? RouteRelayBorder : RouteDirectBorder;
        public Brush RouteBadgeForeground => RouteMode == "RELAY" ? RouteRelayFg : RouteDirectFg;

        public bool HasSteamId => !string.IsNullOrWhiteSpace(SteamId);
        public string SteamIdDisplay => HasSteamId ? SteamId : "не зафиксирован";

        public string StatusDisplay => IsOnline
            ? (Ping >= 0 ? $"В сети: {Ping} мс" : "В сети")
            : (string.IsNullOrWhiteSpace(LastSeen) ? "Был ранее" : LastSeen);

        public string RoleDisplay
        {
            get
            {
                if (IsBanned) return "Забанен";
                if (IsAdmin) return "Админ";
                if (IsPermitted) return "Белый список";
                return "Игрок";
            }
        }

        public Brush StatusBackground => IsOnline ? OnlineBg : OfflineBg;
        public Brush StatusBorder => IsOnline ? OnlineBorder : OfflineBorder;
        public Brush StatusForeground => IsOnline ? OnlineFg : OfflineFg;

        public Brush RoleBackground => IsBanned ? BanBg : (IsAdmin ? AdminBg : (IsPermitted ? OnlineBg : OfflineBg));
        public Brush RoleBorder => IsBanned ? BanBorder : (IsAdmin ? AdminBorder : (IsPermitted ? OnlineBorder : OfflineBorder));
        public Brush RoleForeground => IsBanned ? BanFg : (IsAdmin ? AdminFg : (IsPermitted ? OnlineFg : OfflineFg));
    }

    public sealed class ModSyncItem
    {
        private static readonly Brush ServerBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush ServerBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x4D, 0x33)));
        private static readonly Brush ServerFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));

        private static readonly Brush LibBg = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x1D, 0x28)));
        private static readonly Brush LibBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x3A, 0x52)));
        private static readonly Brush LibFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8E, 0xB4, 0xD8)));

        private static readonly Brush ClientBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush ClientBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x3A)));
        private static readonly Brush ClientFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));

        private static readonly Brush IssueBg = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x20, 0x12)));
        private static readonly Brush IssueBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0x44, 0x1E)));
        private static readonly Brush IssueFg = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x9B, 0x26)));

        private static readonly Brush GoldBg = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xC9, 0x9A, 0x49)));
        private static readonly Brush GoldBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xC9, 0x9A, 0x49)));
        private static readonly Brush GoldFg = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xAD, 0x5E)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("author")] public string Author { get; set; } = "";
        [JsonPropertyName("packageId")] public string PackageId { get; set; } = "";
        [JsonPropertyName("fullName")] public string FullName { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "";
        [JsonPropertyName("scope")] public string Scope { get; set; } = "ServerAndClient"; // ServerAndClient | Library | ClientOnly
        [JsonPropertyName("serverAction")] public string ServerAction { get; set; } = "Installed"; // Installed | SkippedClient
        [JsonPropertyName("issueMessage")] public string IssueMessage { get; set; } = "";
        [JsonPropertyName("hasConfigFile")] public bool HasConfigFile { get; set; }
        [JsonPropertyName("configFileName")] public string ConfigFileName { get; set; } = "";
        [JsonPropertyName("isInternalBridge")] public bool IsInternalBridge { get; set; }

        // Совместимость со старым полем backend, если читается старый отчёт
        [JsonPropertyName("backend")] public string BackendLegacy { get; set; } = "";

        [JsonIgnore] public bool HasIssue => !string.IsNullOrWhiteSpace(IssueMessage);
        [JsonIgnore] public bool IsInstalledOnServer => string.Equals(ServerAction, "Installed", StringComparison.OrdinalIgnoreCase);
        [JsonIgnore] public bool IsClientOnly => string.Equals(ServerAction, "SkippedClient", StringComparison.OrdinalIgnoreCase) || string.Equals(Scope, "ClientOnly", StringComparison.OrdinalIgnoreCase);
        [JsonIgnore] public bool CanEditConfig => HasConfigFile && IsInstalledOnServer && !string.IsNullOrWhiteSpace(ConfigFileName);

        [JsonIgnore]
        public string DisplayNameSafe
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName;
                if (!string.IsNullOrWhiteSpace(PackageId))
                {
                    int idx = PackageId.IndexOf('-');
                    return (idx > 0 && idx < PackageId.Length - 1 ? PackageId[(idx + 1)..] : PackageId).Replace('_', ' ');
                }
                return FullName;
            }
        }

        [JsonIgnore]
        public string AuthorSafe
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Author)) return Author;
                if (!string.IsNullOrWhiteSpace(PackageId))
                {
                    int idx = PackageId.IndexOf('-');
                    if (idx > 0) return PackageId[..idx];
                }
                return "";
            }
        }

        [JsonIgnore] public string VersionDisplay => string.IsNullOrWhiteSpace(Version) ? "-" : Version;

        [JsonIgnore]
        public string SourceDisplay
        {
            get
            {
                string src = !string.IsNullOrWhiteSpace(Source) ? Source : BackendLegacy;
                return string.IsNullOrWhiteSpace(src) ? "Локально" : src;
            }
        }

        [JsonIgnore]
        public string ScopeDisplay => Scope switch
        {
            "Library" => "Библиотека",
            "ClientOnly" => "Только клиент",
            _ => "Сервер и клиент"
        };

        [JsonIgnore]
        public string StatusDisplay => HasIssue
            ? IssueMessage
            : (IsInstalledOnServer ? "Активен на сервере" : "Не нужен серверу");

        [JsonIgnore]
        public Brush ScopeBackground => Scope switch
        {
            "Library" => LibBg,
            "ClientOnly" => ClientBg,
            _ => ServerBg
        };

        [JsonIgnore]
        public Brush ScopeBorder => Scope switch
        {
            "Library" => LibBorder,
            "ClientOnly" => ClientBorder,
            _ => ServerBorder
        };

        [JsonIgnore]
        public Brush ScopeForeground => Scope switch
        {
            "Library" => LibFg,
            "ClientOnly" => ClientFg,
            _ => ServerFg
        };

        [JsonIgnore]
        public Brush SourceBackground => SourceDisplay.Equals("Hexium", StringComparison.OrdinalIgnoreCase) ? GoldBg : ClientBg;
        [JsonIgnore]
        public Brush SourceBorder => SourceDisplay.Equals("Hexium", StringComparison.OrdinalIgnoreCase) ? GoldBorder : ClientBorder;
        [JsonIgnore]
        public Brush SourceForeground => SourceDisplay.Equals("Hexium", StringComparison.OrdinalIgnoreCase) ? GoldFg : ClientFg;

        [JsonIgnore]
        public Brush StatusForeground => HasIssue ? IssueFg : (IsInstalledOnServer ? ServerFg : ClientFg);
        [JsonIgnore]
        public Brush StatusBackground => HasIssue ? IssueBg : Brushes.Transparent;
        [JsonIgnore]
        public Brush StatusBorder => HasIssue ? IssueBorder : Brushes.Transparent;
    }

    public sealed class ModSyncReport
    {
        [JsonPropertyName("timestampUtc")] public string TimestampUtc { get; set; } = "";
        [JsonPropertyName("timestampLocal")] public string TimestampLocal { get; set; } = "";
        [JsonPropertyName("profileDir")] public string ProfileDir { get; set; } = "";
        [JsonPropertyName("targetDir")] public string TargetDir { get; set; } = "";
        [JsonPropertyName("bridgePresent")] public bool BridgePresent { get; set; }
        [JsonPropertyName("filesCopied")] public int FilesCopied { get; set; }
        [JsonPropertyName("filesUnchanged")] public int FilesUnchanged { get; set; }
        [JsonPropertyName("filesRemoved")] public int FilesRemoved { get; set; }
        [JsonPropertyName("issueCount")] public int IssueCount { get; set; }
        [JsonPropertyName("mods")] public List<ModSyncItem> Mods { get; set; } = new();
        [JsonPropertyName("disabled")] public List<ModSyncItem> Disabled { get; set; } = new();

        // Фолбэк для старых отчётов
        [JsonPropertyName("copied")] public List<ModSyncItem>? CopiedLegacy { get; set; }
        [JsonPropertyName("skippedClient")] public List<ModSyncItem>? SkippedLegacy { get; set; }
    }

    public sealed class BackupEntry
    {
        private static readonly Brush TagAutoBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush TagAutoFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));
        private static readonly Brush TagManualBg = Freeze(new SolidColorBrush(Color.FromArgb(0x20, 0xC9, 0x9A, 0x49)));
        private static readonly Brush TagManualFg = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xAD, 0x5E)));
        private static readonly Brush TagSafeBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush TagSafeFg = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
        [JsonPropertyName("fullPath")] public string FullPath { get; set; } = "";
        [JsonPropertyName("worldName")] public string WorldName { get; set; } = "";
        [JsonPropertyName("tag")] public string Tag { get; set; } = "";
        [JsonPropertyName("createdLocal")] public string CreatedLocal { get; set; } = "";
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
        [JsonPropertyName("sizeMB")] public double SizeMB { get; set; }
        [JsonPropertyName("isPinned")] public bool IsPinned { get; set; }
        [JsonPropertyName("pinReason")] public string PinReason { get; set; } = "";

        [JsonIgnore] public DateTime CreatedAt { get; set; }
        [JsonIgnore] public string PinButtonText => IsPinned ? "Открепить" : "Закрепить";
        [JsonIgnore] public string PinBadgeText => string.IsNullOrWhiteSpace(PinReason) ? "Закреплён" : $"Закреплён ({PinReason})";
        [JsonIgnore] public string PinTooltip => IsPinned
            ? $"Защищён от автоудаления ротацией. Причина: {(string.IsNullOrWhiteSpace(PinReason) ? "вручную" : PinReason)}"
            : "Закрепить архив от автоудаления ротацией";

        [JsonIgnore] public string SizeDisplay => SizeMB >= 0.01 ? $"{SizeMB:0.00} МБ" : $"{Math.Max(1, SizeBytes / 1024)} КБ";
        [JsonIgnore] public string TagDisplay => Tag.ToLowerInvariant() switch
        {
            "manual" => "Ручной",
            "auto" => "Авто",
            "prestart" => "До старта",
            "poststop" => "После стопа",
            "prerestore" => "До отката",
            _ => Tag
        };

        [JsonIgnore] public Brush TagBackground => Tag.ToLowerInvariant() switch
        {
            "manual" => TagManualBg,
            "prerestore" => TagSafeBg,
            _ => TagAutoBg
        };

        [JsonIgnore] public Brush TagForeground => Tag.ToLowerInvariant() switch
        {
            "manual" => TagManualFg,
            "prerestore" => TagSafeFg,
            _ => TagAutoFg
        };
    }

    public sealed class NetworkDiagnosticResult
    {
        public bool ZeroTierConnected { get; set; }
        public string ZeroTierIp { get; set; } = "";
        public string ZeroTierAdapter { get; set; } = "";
        public string LanIp { get; set; } = "";
        public int Port { get; set; } = 2456;
        public bool FirewallPrivateEnabled { get; set; }
        public bool FirewallPublicEnabled { get; set; }
        public bool FirewallDisabledOnActiveProfiles => !FirewallPrivateEnabled && !FirewallPublicEnabled;
        public bool FirewallPrivateOk { get; set; }
        public bool FirewallPublicOk { get; set; }
        public bool FirewallAllOk => FirewallPrivateOk && FirewallPublicOk;
        public string FirewallStatusText { get; set; } = "Проверка...";
        public string FirewallDetails { get; set; } = "";
        public string FriendAddress => ZeroTierConnected ? $"{ZeroTierIp}:{Port}" : (!string.IsNullOrEmpty(LanIp) ? $"{LanIp}:{Port}" : "");
    }

    public sealed class GaleProfileInfo
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public bool HasBepInEx { get; set; }
        public string DisplayLabel => HasBepInEx ? $"{Name} (активен)" : $"{Name} (без BepInEx)";
        public override string ToString() => DisplayLabel;
    }

    public enum DiagnosticSeverity
    {
        Warning,
        Blocker
    }

    public enum DiagnosticActionKind
    {
        None,
        SyncMods,
        OpenSettings,
        ShowProblemsTab,
        ShowModsProblems,
        OpenDoctor,
        FixZeroTierPrivate
    }

    public sealed class DiagnosticIssue
    {
        public DiagnosticSeverity Severity { get; init; } = DiagnosticSeverity.Warning;
        public string Title { get; init; } = "";
        public string Message { get; init; } = "";
        public string TargetSection { get; init; } = "Console"; // Console | Mods | Settings
        public DiagnosticActionKind Action { get; init; } = DiagnosticActionKind.None;
        public string ActionLabel { get; init; } = "";
    }

    public sealed class WorldSaveFact
    {
        public bool Exists { get; init; }
        public DateTime LastWriteLocal { get; init; }
        public long TotalBytes { get; init; }
        public string Summary { get; init; } = "";
    }

    public sealed class DiagnosticsReport
    {
        public bool ServerExeOk { get; set; }
        public bool DoorstopOk { get; set; }
        public bool GaleProfileOk { get; set; }
        public bool GaleDbOk { get; set; }
        public bool BridgeOk { get; set; }
        public WorldSaveFact WorldSave { get; set; } = new();
        public List<DiagnosticIssue> Issues { get; } = new();

        public bool HasBlockers => Issues.Exists(i => i.Severity == DiagnosticSeverity.Blocker);
        public bool HasWarnings => Issues.Exists(i => i.Severity == DiagnosticSeverity.Warning);

        public DiagnosticIssue? PrimaryIssue
        {
            get
            {
                var blocker = Issues.Find(i => i.Severity == DiagnosticSeverity.Blocker);
                return blocker ?? (Issues.Count > 0 ? Issues[0] : null);
            }
        }
    }

    public enum ConfigEditorKind
    {
        Bool,
        EnumDropdown,
        NumberRange,
        Number,
        Text
    }

    public sealed class BepInExConfigEntry : INotifyPropertyChanged
    {
        private string _value = "";
        private string _originalValue = "";

        public string Section { get; init; } = "";
        public string Key { get; init; } = "";
        public string Description { get; init; } = "";
        public string SettingType { get; init; } = "String";
        public string DefaultValue { get; init; } = "";
        public List<string> AcceptableValues { get; } = new();
        public double? RangeMin { get; set; }
        public double? RangeMax { get; set; }
        public bool IsIntegerRange { get; set; }
        public bool UseCommaDecimal { get; set; }
        public ConfigEditorKind EditorKind { get; set; } = ConfigEditorKind.Text;
        public int LineIndex { get; set; }

        public string BoolTrueToken { get; set; } = "true";
        public string BoolFalseToken { get; set; } = "false";
        public string SyncScope { get; set; } = ""; // "Synced" | "Local" | ""
        public string DisplayLabelRu { get; set; } = "";
        public string DisplayDescriptionRu { get; set; } = "";
        public string SectionLabelRu { get; set; } = "";
        public bool IsPinned { get; set; }
        public string? RecommendedValue { get; set; }
        public string RecommendationNoteRu { get; set; } = "";
        public Dictionary<string, string>? EnumLabelsRu { get; set; }

        public string OriginalValue
        {
            get => _originalValue;
            set
            {
                _originalValue = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsModified));
                OnPropertyChanged(nameof(CanResetToDefault));
            }
        }

        public string Value
        {
            get => _value;
            set
            {
                if (_value != value)
                {
                    _value = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(BoolValue));
                    OnPropertyChanged(nameof(NumericValue));
                    OnPropertyChanged(nameof(IsModified));
                    OnPropertyChanged(nameof(CanResetToDefault));
                    OnPropertyChanged(nameof(MatchesRecommended));
                }
            }
        }

        public bool BoolValue
        {
            get => IsTruthyToken(Value, BoolTrueToken);
            set => Value = value ? BoolTrueToken : BoolFalseToken;
        }

        private static bool IsTruthyToken(string? raw, string trueToken)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string v = raw.Trim();
            if (!string.IsNullOrEmpty(trueToken) && string.Equals(v, trueToken, StringComparison.OrdinalIgnoreCase))
                return true;
            return v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("on", StringComparison.OrdinalIgnoreCase)
                || v.Equals("enabled", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        public double NumericValue
        {
            get
            {
                string norm = (Value ?? "").Replace(',', '.');
                if (double.TryParse(norm, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                    return d;
                return RangeMin ?? 0;
            }
            set
            {
                double v = value;
                if (RangeMin.HasValue) v = Math.Max(RangeMin.Value, v);
                if (RangeMax.HasValue) v = Math.Min(RangeMax.Value, v);
                string formatted = IsIntegerRange
                    ? Math.Round(v).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : Math.Round(v, 3).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                if (UseCommaDecimal) formatted = formatted.Replace('.', ',');
                Value = formatted;
            }
        }

        public string FormatValueRu(string? raw)
        {
            string val = raw ?? "";
            if (EditorKind == ConfigEditorKind.Bool)
                return IsTruthyToken(val, BoolTrueToken) ? "Включено" : "Выключено";
            if (EnumLabelsRu != null && EnumLabelsRu.TryGetValue(val, out string? ru) && !string.IsNullOrWhiteSpace(ru))
                return ru;
            if (EnumLabelsRu != null)
            {
                foreach (var kv in EnumLabelsRu)
                {
                    if (string.Equals(kv.Key, val, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                        return kv.Value;
                }
            }
            return val;
        }

        public double RangeStep => IsIntegerRange ? 1.0 : ((RangeMax.HasValue && RangeMin.HasValue && (RangeMax.Value - RangeMin.Value) <= 2.0) ? 0.01 : 0.1);
        public bool IsModified => !string.Equals(Value, OriginalValue, StringComparison.Ordinal);
        public bool CanResetToDefault => !string.IsNullOrEmpty(DefaultValue) && !string.Equals(Value, DefaultValue, StringComparison.OrdinalIgnoreCase);
        public bool HasDescription => !string.IsNullOrWhiteSpace(EffectiveDescription);
        public bool HasDefault => !string.IsNullOrWhiteSpace(DefaultValue);
        public bool HasRecommendation => !string.IsNullOrWhiteSpace(RecommendedValue);
        public bool MatchesRecommended => HasRecommendation && string.Equals(Value, RecommendedValue, StringComparison.OrdinalIgnoreCase);
        public string EffectiveLabel => string.IsNullOrWhiteSpace(DisplayLabelRu) ? Key : DisplayLabelRu;
        public string EffectiveDescription => string.IsNullOrWhiteSpace(DisplayDescriptionRu) ? Description : DisplayDescriptionRu;
        public string EffectiveSectionName => string.IsNullOrWhiteSpace(SectionLabelRu) ? Section : SectionLabelRu;
        public string DefaultHint => HasDefault ? $"Стандарт мода: {FormatValueRu(DefaultValue)}" : "";
        public string RecommendedValueLabelRu => HasRecommendation ? FormatValueRu(RecommendedValue) : "";

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public sealed class BepInExConfigSection
    {
        public string Name { get; init; } = "";
        public string DisplayNameRu { get; set; } = "";
        public string EffectiveName => string.IsNullOrWhiteSpace(DisplayNameRu) ? Name : DisplayNameRu;
        public List<BepInExConfigEntry> Entries { get; } = new();
    }

    public sealed class BepInExConfigFile : INotifyPropertyChanged
    {
        public string FullPath { get; init; } = "";
        public string FileName { get; init; } = "";
        public string PluginName { get; set; } = "";
        public string PluginVersion { get; set; } = "";
        public string PluginGuid { get; set; } = "";
        public string DisplayTitleRu { get; set; } = "";
        public string SummaryRu { get; set; } = "";
        public bool IsPinnedSummaryVirtual { get; init; }
        public int VirtualPinnedCount { get; set; }
        public List<string> RawLines { get; } = new();
        public List<BepInExConfigSection> Sections { get; } = new();
        public string NewLine { get; set; } = "\r\n";

        public string DisplayTitle => !string.IsNullOrWhiteSpace(DisplayTitleRu)
            ? DisplayTitleRu
            : (string.IsNullOrWhiteSpace(PluginName)
                ? System.IO.Path.GetFileNameWithoutExtension(FileName)
                : PluginName);

        public string SidebarSubtitle => IsPinnedSummaryVirtual
            ? $"Ключевых параметров: {VirtualPinnedCount}"
            : FileName;

        public int PinnedCount
        {
            get
            {
                if (IsPinnedSummaryVirtual) return VirtualPinnedCount;
                int c = 0;
                foreach (var s in Sections)
                    foreach (var e in s.Entries)
                        if (e.IsPinned) c++;
                return c;
            }
        }

        public int TotalEntries
        {
            get
            {
                int c = 0;
                foreach (var s in Sections) c += s.Entries.Count;
                return c;
            }
        }

        public bool HasUnsavedChanges
        {
            get
            {
                foreach (var s in Sections)
                {
                    foreach (var e in s.Entries)
                    {
                        if (e.IsModified) return true;
                    }
                }
                return false;
            }
        }

        public void NotifyDirtyChanged() => OnPropertyChanged(nameof(HasUnsavedChanges));

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public sealed class ModifierOptionItem
    {
        public string Value { get; init; } = "";
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }
}
