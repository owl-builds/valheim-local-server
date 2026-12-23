<#
.SYNOPSIS
    Синхронизация серверных модов Valheim из профиля Gale Mod Manager в локальную папку server_bepinex.
.DESCRIPTION
    Читает установленные и включённые моды из базы Gale (data.sqlite3),
    получает категории пакетов через публичные API Thunderstore и Hexium (с локальным кэшем),
    автоматически отсекает чисто клиентские моды и безопасно зеркалирует core, plugins, patchers и config.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ProfileDir,

    [string]$TargetDir = '',

    [string]$CacheDir = '',

    [int]$CacheTtlMinutes = 60,

    [string]$GaleDataDir = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$scriptBase = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} else {
    Split-Path -Path $MyInvocation.MyCommand.Path -Parent
}
if ([string]::IsNullOrWhiteSpace($TargetDir)) { $TargetDir = Join-Path $scriptBase 'server_bepinex' }
if ([string]::IsNullOrWhiteSpace($CacheDir))  { $CacheDir  = Join-Path $scriptBase '.cache' }

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Встроенные .NET-хелперы:
# 1) GaleSqliteReader - чтение data.sqlite3 через системную C:\Windows\System32\winsqlite3.dll (без сторонних утилит).
# 2) FastPackageCatalog - потоковый JSON-парсер для больших каталогов Thunderstore (~189 МБ) и Hexium (~24 МБ)
#    с сохранением и чтением компактного кэша категорий.
if (-not ([System.Management.Automation.PSTypeName]'ValheimSync.GaleSqliteReader').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace ValheimSync {
    public static class GaleSqliteReader {
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_DONE = 101;
        private const int SQLITE_OPEN_READONLY = 1;
        private const int SQLITE_OPEN_READWRITE = 2;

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
        private static extern int sqlite3_column_count(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_name(IntPtr pStmt, int n);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr pStmt, int iCol);

        private static string PtrToUtf8(IntPtr ptr) {
            if (ptr == IntPtr.Zero) return null;
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private static void CopySharedFile(string src, string dst) {
            using (var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None)) {
                inFs.CopyTo(outFs, 65536);
            }
        }

        private static List<Dictionary<string, string>> QueryInternal(string dbPath, string sql, int openFlags) {
            var rows = new List<Dictionary<string, string>>();
            byte[] pathBytes = Encoding.UTF8.GetBytes(dbPath + "\0");
            IntPtr db;
            int rc = sqlite3_open_v2(pathBytes, out db, openFlags, IntPtr.Zero);
            if (rc != SQLITE_OK) {
                if (db != IntPtr.Zero) sqlite3_close(db);
                throw new IOException("sqlite3_open_v2 failed with code " + rc);
            }
            try {
                sqlite3_busy_timeout(db, 5000);
                byte[] sqlBytes = Encoding.UTF8.GetBytes(sql + "\0");
                IntPtr stmt;
                rc = sqlite3_prepare_v2(db, sqlBytes, -1, out stmt, IntPtr.Zero);
                if (rc != SQLITE_OK) {
                    throw new IOException("sqlite3_prepare_v2 failed with code " + rc);
                }
                try {
                    int cols = sqlite3_column_count(stmt);
                    while ((rc = sqlite3_step(stmt)) == SQLITE_ROW) {
                        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < cols; i++) {
                            string name = PtrToUtf8(sqlite3_column_name(stmt, i));
                            string val = (sqlite3_column_type(stmt, i) == 5) ? null : PtrToUtf8(sqlite3_column_text(stmt, i));
                            row[name] = val;
                        }
                        rows.Add(row);
                    }
                    if (rc != SQLITE_DONE) {
                        throw new IOException("sqlite3_step failed with code " + rc);
                    }
                } finally {
                    sqlite3_finalize(stmt);
                }
            } finally {
                sqlite3_close(db);
            }
            return rows;
        }

        public static List<Dictionary<string, string>> Query(string dbPath, string sql) {
            try {
                return QueryInternal(dbPath, sql, SQLITE_OPEN_READONLY);
            } catch {
                // Фолбэк при блокировке БД/WAL открытым Gale: копируем с FileShare.ReadWrite|Delete во временную папку и читаем снапшот.
                string tempDir = Path.Combine(Path.GetTempPath(), "valheim_gale_db_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try {
                    string tempDb = Path.Combine(tempDir, "data.sqlite3");
                    CopySharedFile(dbPath, tempDb);
                    foreach (string suffix in new[] { "-wal", "-shm" }) {
                        string sidecar = dbPath + suffix;
                        if (File.Exists(sidecar)) {
                            try { CopySharedFile(sidecar, tempDb + suffix); } catch { }
                        }
                    }
                    return QueryInternal(tempDb, sql, SQLITE_OPEN_READWRITE);
                } finally {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }
    }

    public static class FastPackageCatalog {
        private sealed class CharSource {
            private readonly StreamReader _sr;
            private readonly char[] _buf = new char[65536];
            private int _pos = 0;
            private int _len = 0;

            public CharSource(StreamReader sr) { _sr = sr; }

            public int Read() {
                if (_pos >= _len) {
                    _len = _sr.Read(_buf, 0, _buf.Length);
                    _pos = 0;
                    if (_len == 0) return -1;
                }
                return _buf[_pos++];
            }

            public int Peek() {
                if (_pos >= _len) {
                    _len = _sr.Read(_buf, 0, _buf.Length);
                    _pos = 0;
                    if (_len == 0) return -1;
                }
                return _buf[_pos];
            }
        }

        private static string ReadJsonString(CharSource r) {
            var sb = new StringBuilder(64);
            int ch;
            while ((ch = r.Read()) != -1) {
                if (ch == '"') return sb.ToString();
                if (ch == '\\') {
                    int esc = r.Read();
                    if (esc == -1) break;
                    switch (esc) {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            char[] hex = new char[4];
                            for (int i = 0; i < 4; i++) {
                                int hc = r.Read();
                                hex[i] = (hc == -1) ? '0' : (char)hc;
                            }
                            sb.Append((char)Convert.ToInt32(new string(hex), 16));
                            break;
                        default: sb.Append((char)esc); break;
                    }
                } else {
                    sb.Append((char)ch);
                }
            }
            return sb.ToString();
        }

        private static void SkipJsonString(CharSource r) {
            int ch;
            while ((ch = r.Read()) != -1) {
                if (ch == '"') return;
                if (ch == '\\') r.Read();
            }
        }

        private static int SkipWs(CharSource r) {
            int ch;
            while ((ch = r.Read()) != -1) {
                if (ch != ' ' && ch != '\t' && ch != '\r' && ch != '\n') return ch;
            }
            return -1;
        }

        private static Dictionary<string, List<string>> ParsePackageArrayStream(StreamReader sr) {
            var r = new CharSource(sr);
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int ch = SkipWs(r);
            if (ch != '[') return result;

            while (true) {
                ch = SkipWs(r);
                if (ch == -1 || ch == ']') break;
                if (ch == ',') continue;
                if (ch != '{') break;

                string fullName = null;
                List<string> cats = null;

                while (true) {
                    ch = SkipWs(r);
                    if (ch == -1 || ch == '}') break;
                    if (ch == ',') continue;
                    if (ch != '"') break;

                    string key = ReadJsonString(r);
                    ch = SkipWs(r);
                    if (ch != ':') break;
                    ch = SkipWs(r);

                    if (key == "full_name" && ch == '"') {
                        fullName = ReadJsonString(r);
                    } else if (key == "categories" && ch == '[') {
                        cats = new List<string>();
                        while (true) {
                            int c2 = SkipWs(r);
                            if (c2 == -1 || c2 == ']') break;
                            if (c2 == ',') continue;
                            if (c2 == '"') cats.Add(ReadJsonString(r));
                        }
                    } else {
                        if (ch == '"') {
                            SkipJsonString(r);
                        } else if (ch == '{' || ch == '[') {
                            int depth = 1;
                            int c2;
                            while (depth > 0 && (c2 = r.Read()) != -1) {
                                if (c2 == '"') SkipJsonString(r);
                                else if (c2 == '{' || c2 == '[') depth++;
                                else if (c2 == '}' || c2 == ']') depth--;
                            }
                        } else {
                            while (true) {
                                int p = r.Peek();
                                if (p == -1 || p == ',' || p == '}' || p == ']' || p == ' ' || p == '\t' || p == '\r' || p == '\n') break;
                                r.Read();
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(fullName)) {
                    result[fullName] = cats ?? new List<string>();
                }
            }
            return result;
        }

        public static Dictionary<string, List<string>> FetchFromApi(string url, int timeoutMs) {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.UserAgent = "ValheimServerTools/1.0";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var sr = new StreamReader(stream, Encoding.UTF8, false, 65536)) {
                return ParsePackageArrayStream(sr);
            }
        }

        public static Dictionary<string, List<string>> LoadFromPackageArrayFile(string path) {
            using (var sr = new StreamReader(path, Encoding.UTF8, true, 65536)) {
                return ParsePackageArrayStream(sr);
            }
        }

        private static string EscapeJson(string s) {
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s) {
                switch (c) {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static void SaveCompactCache(string path, Dictionary<string, List<string>> map) {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmpPath = path + ".tmp";
            using (var sw = new StreamWriter(tmpPath, false, new UTF8Encoding(false), 65536)) {
                sw.Write('{');
                bool firstKey = true;
                foreach (var kv in map) {
                    if (!firstKey) sw.Write(',');
                    firstKey = false;
                    sw.Write('"');
                    sw.Write(EscapeJson(kv.Key));
                    sw.Write("\":[");
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++) {
                        if (i > 0) sw.Write(',');
                        sw.Write('"');
                        sw.Write(EscapeJson(list[i]));
                        sw.Write('"');
                    }
                    sw.Write(']');
                }
                sw.Write('}');
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmpPath, path);
        }

        public static Dictionary<string, List<string>> LoadCompactCache(string path) {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            using (var sr = new StreamReader(path, Encoding.UTF8, true, 65536)) {
                var r = new CharSource(sr);
                int ch = SkipWs(r);
                if (ch != '{') return result;
                while (true) {
                    ch = SkipWs(r);
                    if (ch == -1 || ch == '}') break;
                    if (ch == ',') continue;
                    if (ch != '"') break;
                    string key = ReadJsonString(r);
                    ch = SkipWs(r);
                    if (ch != ':') break;
                    ch = SkipWs(r);
                    if (ch != '[') break;
                    var cats = new List<string>();
                    while (true) {
                        int c2 = SkipWs(r);
                        if (c2 == -1 || c2 == ']') break;
                        if (c2 == ',') continue;
                        if (c2 == '"') cats.Add(ReadJsonString(r));
                    }
                    result[key] = cats;
                }
            }
            return result;
        }
    }
}
'@
}

function Normalize-PathKey {
    param([string]$PathValue)
    if ([string]::IsNullOrWhiteSpace($PathValue)) { return '' }
    try {
        return ([System.IO.Path]::GetFullPath($PathValue)).TrimEnd('\', '/').ToLowerInvariant()
    } catch {
        return $PathValue.TrimEnd('\', '/').ToLowerInvariant()
    }
}

function Find-GaleDatabase {
    param(
        [string]$StartDir,
        [string]$ExplicitDataDir
    )
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDataDir)) {
        $candidate = Join-Path $ExplicitDataDir 'data.sqlite3'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }

    # Поднимаемся вверх от папки профиля, чтобы найти data.sqlite3
    $curr = $StartDir
    for ($i = 0; $i -lt 7; $i++) {
        if ([string]::IsNullOrWhiteSpace($curr)) { break }
        $candidate = Join-Path $curr 'data.sqlite3'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
        $parent = Split-Path -Path $curr -Parent
        if ($parent -eq $curr) { break }
        $curr = $parent
    }

    # Стандартное расположение Gale в %APPDATA%
    $defaultDb = Join-Path $env:APPDATA 'com.kesomannen.gale\data.sqlite3'
    if (Test-Path -LiteralPath $defaultDb) { return $defaultDb }

    return $null
}

function Extract-PackageId {
    param([string]$FullName)
    if ([string]::IsNullOrWhiteSpace($FullName)) { return '' }
    # Формат Gale: Owner-PackageName-Major.Minor.Patch (отрезаем суффикс версии)
    if ($FullName -match '^(?<pkg>.+?)-\d+\.\d+\.\d+(?:[.-].+)?$') {
        return $Matches['pkg']
    }
    return $FullName
}

function Get-CatalogForBackend {
    param(
        [ValidateSet('Thunderstore', 'Hexium')]
        [string]$Backend,
        [string]$CacheRoot,
        [int]$TtlMinutes,
        [string]$GaleRootDir
    )

    $cacheFile = Join-Path $CacheRoot ("{0}_valheim_categories.json" -f $Backend.ToLowerInvariant())
    $urls = if ($Backend -eq 'Thunderstore') {
        @('https://thunderstore.io/c/valheim/api/v1/package/')
    } else {
        @('https://hexium.gg/c/valheim/api/v1/package/', 'https://valheim.hexium.gg/api/v1/package/')
    }
    $galeLocalCache = if (-not [string]::IsNullOrWhiteSpace($GaleRootDir)) {
        Join-Path $GaleRootDir ("valheim\{0}_cache.json" -f $Backend.ToLowerInvariant())
    } else {
        ''
    }

    $map = $null
    $statusText = ''

    # 1. Проверяем свежий локальный кэш
    if (Test-Path -LiteralPath $cacheFile) {
        $item = Get-Item -LiteralPath $cacheFile
        $ageMin = ((Get-Date) - $item.LastWriteTime).TotalMinutes
        if ($ageMin -lt $TtlMinutes -and $item.Length -gt 2) {
            try {
                $map = [ValheimSync.FastPackageCatalog]::LoadCompactCache($cacheFile)
                $statusText = "из локального кэша (возраст $([Math]::Round($ageMin, 1)) мин, пакетов: $($map.Count))"
            } catch {
                Write-Host "[WARN] Не удалось прочитать кэш $Backend ($cacheFile): $($_.Exception.Message)" -ForegroundColor Yellow
                $map = $null
            }
        }
    }

    # 2. Если кэша нет или он устарел - обновляем из публичного API
    if ($null -eq $map) {
        $lastErr = ''
        foreach ($url in $urls) {
            try {
                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                $fetched = [ValheimSync.FastPackageCatalog]::FetchFromApi($url, 45000)
                $sw.Stop()
                if ($fetched.Count -gt 0) {
                    $map = $fetched
                    [ValheimSync.FastPackageCatalog]::SaveCompactCache($cacheFile, $map)
                    $statusText = "обновлён из API за $([Math]::Round($sw.Elapsed.TotalSeconds, 2)) с (пакетов: $($map.Count))"
                    break
                }
            } catch {
                $lastErr = "$url -> $($_.Exception.Message)"
            }
        }

        # 3. Фолбэк на устаревший локальный кэш при недоступности сети/API
        if ($null -eq $map -and (Test-Path -LiteralPath $cacheFile)) {
            try {
                $map = [ValheimSync.FastPackageCatalog]::LoadCompactCache($cacheFile)
                $statusText = "API недоступен ($lastErr), использован устаревший кэш (пакетов: $($map.Count))"
                Write-Host "[WARN] ${Backend}: $statusText" -ForegroundColor Yellow
            } catch {
                $map = $null
            }
        }

        if ($null -eq $map) {
            $map = New-Object 'System.Collections.Generic.Dictionary[string,System.Collections.Generic.List[string]]' ([System.StringComparer]::OrdinalIgnoreCase)
            $statusText = "API недоступен ($lastErr)"
            Write-Host "[WARN] ${Backend}: $statusText" -ForegroundColor Yellow
        }
    }

    # 4. Дополняем отсутствующие записи из собственного локального кэша Gale (если он есть)
    if (-not [string]::IsNullOrWhiteSpace($galeLocalCache) -and (Test-Path -LiteralPath $galeLocalCache)) {
        try {
            $galeMap = [ValheimSync.FastPackageCatalog]::LoadFromPackageArrayFile($galeLocalCache)
            $added = 0
            foreach ($kv in $galeMap.GetEnumerator()) {
                if (-not $map.ContainsKey($kv.Key)) {
                    $map[$kv.Key] = $kv.Value
                    $added++
                }
            }
            if ($added -gt 0) {
                $statusText += " + $added из кэша Gale"
            }
        } catch {
            Write-Host "[WARN] Не удалось прочитать локальный кэш Gale ($galeLocalCache): $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }

    return [PSCustomObject]@{
        Backend = $Backend
        Catalog = $map
        Status  = $statusText
    }
}

function Extract-PackageVersion {
    param([string]$FullName)
    if (-not [string]::IsNullOrWhiteSpace($FullName) -and $FullName -match '-(\d+\.\d+\.\d+(?:[.-].+)?)$') {
        return $Matches[1]
    }
    return ''
}

function Split-PackageAuthorAndName {
    param(
        [string]$PackageId,
        [string]$ManifestName = ''
    )
    $author = ''
    $rawName = $PackageId
    if (-not [string]::IsNullOrWhiteSpace($PackageId)) {
        $dashIdx = $PackageId.IndexOf('-')
        if ($dashIdx -gt 0 -and $dashIdx -lt ($PackageId.Length - 1)) {
            $author = $PackageId.Substring(0, $dashIdx).Trim()
            $rawName = $PackageId.Substring($dashIdx + 1).Trim()
        }
    }
    $display = if (-not [string]::IsNullOrWhiteSpace($ManifestName)) {
        $ManifestName.Trim()
    } else {
        $rawName
    }
    $display = ($display -replace '_', ' ').Trim()
    if ([string]::IsNullOrWhiteSpace($display)) { $display = $PackageId }
    return [PSCustomObject]@{
        Author      = $author
        DisplayName = $display
    }
}

function ConvertTo-ComparableVersion {
    param([string]$VersionStr)
    if ([string]::IsNullOrWhiteSpace($VersionStr)) { return $null }
    if ($VersionStr -match '(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?') {
        $a = [int]$Matches[1]
        $b = if ($Matches[2]) { [int]$Matches[2] } else { 0 }
        $c = if ($Matches[3]) { [int]$Matches[3] } else { 0 }
        $d = if ($Matches[4]) { [int]$Matches[4] } else { 0 }
        return New-Object System.Version($a, $b, $c, $d)
    }
    return $null
}

function Compare-ModVersion {
    param(
        [string]$InstalledVer,
        [string]$RequiredVer
    )
    $vInst = ConvertTo-ComparableVersion $InstalledVer
    $vReq  = ConvertTo-ComparableVersion $RequiredVer
    if ($null -eq $vInst -or $null -eq $vReq) { return 0 }
    return $vInst.CompareTo($vReq)
}

function Normalize-Token {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    return (($Value -replace '[^a-zA-Z0-9]', '').ToLowerInvariant())
}

function Classify-ModByCategories {
    param(
        [string[]]$Categories,
        [string]$SourceLabel,
        [string]$PackageId,
        [string]$DisplayName,
        [string]$FullName,
        [System.Collections.Generic.HashSet[string]]$ForceClientSet
    )

    if ($null -ne $ForceClientSet -and $ForceClientSet.Count -gt 0) {
        if ($ForceClientSet.Contains($PackageId) -or $ForceClientSet.Contains($DisplayName) -or $ForceClientSet.Contains($FullName)) {
            return [PSCustomObject]@{
                Scope        = 'ClientOnly'
                ServerAction = 'SkippedClient'
            }
        }
    }

    if ($null -eq $Categories -or $Categories.Count -eq 0) {
        return [PSCustomObject]@{
            Scope        = 'ServerAndClient'
            ServerAction = 'Installed'
        }
    }

    # Нормализованные теги сторон:
    # Thunderstore: "Client-side", "Server-side", "Libraries"
    # Hexium: "Client-only", "Server-only", "Client & Server", "Client (& Server)"
    $hasClientOnly = $false
    $hasServerCompat = $false
    $isLibrary = $false

    foreach ($cat in $Categories) {
        if ([string]::IsNullOrWhiteSpace($cat)) { continue }
        $norm = $cat.Trim()
        if ($norm -ieq 'Libraries' -or $norm -ieq 'Library') {
            $isLibrary = $true
        }
        if ($norm -match '^(Client-side|Client-only)$') {
            $hasClientOnly = $true
        } elseif ($norm -match '^(Server-side|Server-only|Client\s*&\s*Server|Client\s*\(&\s*Server\))$') {
            $hasServerCompat = $true
        }
    }

    if ($hasClientOnly -and -not $hasServerCompat) {
        return [PSCustomObject]@{
            Scope        = 'ClientOnly'
            ServerAction = 'SkippedClient'
        }
    }

    if ($isLibrary) {
        return [PSCustomObject]@{
            Scope        = 'Library'
            ServerAction = 'Installed'
        }
    }

    return [PSCustomObject]@{
        Scope        = 'ServerAndClient'
        ServerAction = 'Installed'
    }
}

# ==============================================================================
# 1. Загрузка опционального server_config.json (ForceClientOnlyMods) и поиск базы Gale
# ==============================================================================
Write-Host '============================================================' -ForegroundColor Cyan
Write-Host '  Синхронизация модов Valheim (Gale -> server_bepinex)' -ForegroundColor Cyan
Write-Host '============================================================' -ForegroundColor Cyan

$forceClientSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$serverCfgPath = Join-Path $scriptBase 'server_config.json'
if (Test-Path -LiteralPath $serverCfgPath) {
    try {
        $scObj = Get-Content -LiteralPath $serverCfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($scObj -and $scObj.PSObject.Properties['ForceClientOnlyMods'] -and $null -ne $scObj.ForceClientOnlyMods) {
            foreach ($fc in @($scObj.ForceClientOnlyMods)) {
                $fcStr = [string]$fc
                if (-not [string]::IsNullOrWhiteSpace($fcStr)) {
                    $null = $forceClientSet.Add($fcStr.Trim())
                }
            }
        }
    } catch {
        Write-Host "[WARN] Не удалось прочитать ForceClientOnlyMods из server_config.json: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

$dbPath = Find-GaleDatabase -StartDir $ProfileDir -ExplicitDataDir $GaleDataDir
$galeRoot = if ($dbPath) { Split-Path -Path $dbPath -Parent } else { '' }
$resolvedProfileDir = $ProfileDir
$profileRecord = $null

if ($dbPath) {
    try {
        $rows = [ValheimSync.GaleSqliteReader]::Query(
            $dbPath,
            "SELECT id, name, path, game_slug, mods FROM profiles WHERE lower(game_slug) = 'valheim'"
        )
        $targetKey = Normalize-PathKey $ProfileDir
        foreach ($r in $rows) {
            if ((Normalize-PathKey $r['path']) -eq $targetKey) {
                $profileRecord = $r
                break
            }
        }

        if ($null -eq $profileRecord -and -not (Test-Path -LiteralPath $ProfileDir)) {
            $leafName = Split-Path -Path $ProfileDir -Leaf
            foreach ($r in $rows) {
                if ($r['name'] -ieq $leafName -and (Test-Path -LiteralPath $r['path'])) {
                    $profileRecord = $r
                    $resolvedProfileDir = $r['path']
                    Write-Host "[WARN] Указанный путь профиля не найден: $ProfileDir" -ForegroundColor Yellow
                    Write-Host "[WARN] Найден фактический путь профиля '$leafName' в базе Gale: $resolvedProfileDir" -ForegroundColor Yellow
                    break
                }
            }
        }
    } catch {
        Write-Host "[WARN] Не удалось прочитать базу Gale ($dbPath): $($_.Exception.Message)" -ForegroundColor Yellow
    }
} else {
    Write-Host '[WARN] База Gale (data.sqlite3) не найдена - список модов будет определён по папкам профиля.' -ForegroundColor Yellow
}

if (-not (Test-Path -LiteralPath $resolvedProfileDir)) {
    Write-Host "[ERROR] Папка профиля Gale не найдена: $resolvedProfileDir" -ForegroundColor Red
    exit 1
}

$sourceBepInEx = Join-Path $resolvedProfileDir 'BepInEx'
if (-not (Test-Path -LiteralPath $sourceBepInEx)) {
    Write-Host "[ERROR] В профиле отсутствует папка BepInEx: $sourceBepInEx" -ForegroundColor Red
    exit 1
}

$sourcePreloader = Join-Path $sourceBepInEx 'core\BepInEx.Preloader.dll'
if (-not (Test-Path -LiteralPath $sourcePreloader)) {
    Write-Host "[ERROR] В профиле не найден BepInEx.Preloader.dll: $sourcePreloader" -ForegroundColor Red
    Write-Host '[ERROR] Убедитесь, что в профиле Gale установлен BepInExPack_Valheim.' -ForegroundColor Red
    exit 1
}

Write-Host "Профиль Gale : $resolvedProfileDir"
Write-Host "Целевая папка: $TargetDir"

# ==============================================================================
# 2. Разбор установленных модов из профиля Gale
# ==============================================================================
$enabledMods = New-Object System.Collections.Generic.List[object]
$disabledMods = New-Object System.Collections.Generic.List[object]
$knownModIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$activePackageVersions = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
$activeShortVersions = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)

if ($null -ne $profileRecord -and -not [string]::IsNullOrWhiteSpace($profileRecord['mods'])) {
    $rawMods = ConvertFrom-Json -InputObject $profileRecord['mods']
    $parsedMods = @()
    if ($null -ne $rawMods) {
        if ($rawMods -is [System.Array]) { $parsedMods = $rawMods } else { $parsedMods = @($rawMods) }
    }
    foreach ($m in $parsedMods) {
        if ($null -eq $m) { continue }
        $fullName = if ($m.PSObject.Properties['fullName']) { [string]$m.fullName } elseif ($m.PSObject.Properties['name']) { [string]$m.name } else { '' }
        if ([string]::IsNullOrWhiteSpace($fullName)) { continue }

        $pkgId = Extract-PackageId $fullName
        $ver = Extract-PackageVersion $fullName
        $isEnabled = if ($m.PSObject.Properties['enabled']) { [bool]$m.enabled } else { $true }

        # Фиксируем версию загрузчика BepInExPack_Valheim до исключения из списка модов,
        # чтобы корректно проверять зависимости модов от BepInExPack_Valheim.
        if ($pkgId -match '(^|-)BepInExPack(_Valheim)?$') {
            if ($isEnabled -and -not [string]::IsNullOrWhiteSpace($ver)) {
                $activePackageVersions[$pkgId] = $ver
                $shortBep = if ($pkgId -match '^[^-]+-(.+)$') { $Matches[1] } else { $pkgId }
                $activeShortVersions[$shortBep] = $ver
            }
            continue
        }

        $null = $knownModIds.Add($pkgId)
        $backend = if ($m.PSObject.Properties['backend'] -and -not [string]::IsNullOrWhiteSpace([string]$m.backend)) {
            [string]$m.backend
        } else {
            'Local'
        }

        if ($isEnabled) {
            $activePackageVersions[$pkgId] = $ver
            $shortKey = if ($pkgId -match '^[^-]+-(.+)$') { $Matches[1] } else { $pkgId }
            if (-not $activeShortVersions.ContainsKey($shortKey)) {
                $activeShortVersions[$shortKey] = $ver
            }
        }

        $entry = [PSCustomObject]@{
            PackageId = $pkgId
            FullName  = $fullName
            Version   = $ver
            Backend   = $backend
            Enabled   = $isEnabled
        }

        if ($isEnabled) { $enabledMods.Add($entry) } else { $disabledMods.Add($entry) }
    }
} else {
    Write-Host '[WARN] Запись профиля не найдена в data.sqlite3; сканирую папки plugins и patchers напрямую.' -ForegroundColor Yellow
    foreach ($sub in @('plugins', 'patchers')) {
        $subPath = Join-Path $sourceBepInEx $sub
        if (-not (Test-Path -LiteralPath $subPath)) { continue }
        Get-ChildItem -LiteralPath $subPath -Directory | ForEach-Object {
            if ($_.Name -like '*.old') { return }
            if ($_.Name -match '(^|-)BepInExPack(_Valheim)?$') { return }
            if ($knownModIds.Add($_.Name)) {
                $enabledMods.Add([PSCustomObject]@{
                    PackageId = $_.Name
                    FullName  = $_.Name
                    Version   = ''
                    Backend   = 'Local'
                    Enabled   = $true
                })
                $activePackageVersions[$_.Name] = ''
            }
        }
    }
}

# Резервное определение версии BepInExPack, если в БД её не оказалось
if (-not ($activeShortVersions.ContainsKey('BepInExPack_Valheim'))) {
    $bepDll = Join-Path $sourceBepInEx 'core\BepInEx.dll'
    if (Test-Path -LiteralPath $bepDll) {
        $resolvedBepVer = '5.4.2360'
        try {
            $fv = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($bepDll).FileVersion
            if (-not [string]::IsNullOrWhiteSpace($fv) -and (Compare-ModVersion -InstalledVer $fv -RequiredVer '5.4.2300') -ge 0) {
                $resolvedBepVer = $fv
            }
        } catch { }
        $activePackageVersions['denikson-BepInExPack_Valheim'] = $resolvedBepVer
        $activeShortVersions['BepInExPack_Valheim'] = $resolvedBepVer
    }
}

# ==============================================================================
# 3. Загрузка каталогов Thunderstore и Hexium (с локальным кэшем)
# ==============================================================================
$needThunderstore = $false
$needHexium = $false
foreach ($m in $enabledMods) {
    if ($m.Backend -ieq 'Thunderstore') { $needThunderstore = $true }
    elseif ($m.Backend -ieq 'Hexium') { $needHexium = $true }
    elseif ($m.Backend -ieq 'Unknown') { $needThunderstore = $true; $needHexium = $true }
}

$catalogs = @{}
if ($needThunderstore) {
    $res = Get-CatalogForBackend -Backend 'Thunderstore' -CacheRoot $CacheDir -TtlMinutes $CacheTtlMinutes -GaleRootDir $galeRoot
    $catalogs['Thunderstore'] = $res.Catalog
    Write-Host "Thunderstore : $($res.Status)"
}
if ($needHexium) {
    $res = Get-CatalogForBackend -Backend 'Hexium' -CacheRoot $CacheDir -TtlMinutes $CacheTtlMinutes -GaleRootDir $galeRoot
    $catalogs['Hexium'] = $res.Catalog
    Write-Host "Hexium       : $($res.Status)"
}

# ==============================================================================
# 4. Классификация включённых модов + честная проверка manifest.json и целостности
# ==============================================================================
$userModsReport = New-Object System.Collections.Generic.List[object]
$installedMods = New-Object System.Collections.Generic.List[object]
$skippedClientReport = New-Object System.Collections.Generic.List[object]
$realIssuesReport = New-Object System.Collections.Generic.List[object]

$excludedModIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($d in $disabledMods) {
    $null = $excludedModIds.Add($d.PackageId)
}

foreach ($m in $enabledMods) {
    # Исключаем служебный мост из пользовательского списка модов (он защищён отдельно)
    if ($m.PackageId -ieq '_ValheimPanelBridge') { continue }

    $modDirs = New-Object System.Collections.Generic.List[string]
    foreach ($sub in @('plugins', 'patchers')) {
        $cand = Join-Path (Join-Path $sourceBepInEx $sub) $m.PackageId
        if (Test-Path -LiteralPath $cand -PathType Container) { $modDirs.Add($cand) }
    }

    # Чтение manifest.json (если присутствует)
    $manifestObj = $null
    $manifestName = ''
    foreach ($md in $modDirs) {
        $mfPath = Join-Path $md 'manifest.json'
        if (Test-Path -LiteralPath $mfPath) {
            try {
                $manifestObj = Get-Content -LiteralPath $mfPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($manifestObj -and $manifestObj.PSObject.Properties['name'] -and -not [string]::IsNullOrWhiteSpace([string]$manifestObj.name)) {
                    $manifestName = [string]$manifestObj.name
                }
                break
            } catch {
                $manifestObj = $null
            }
        }
    }

    $splitInfo = Split-PackageAuthorAndName -PackageId $m.PackageId -ManifestName $manifestName
    $ver = $m.Version
    if ([string]::IsNullOrWhiteSpace($ver) -and $null -ne $manifestObj -and $manifestObj.PSObject.Properties['version_number']) {
        $ver = [string]$manifestObj.version_number
        if (-not [string]::IsNullOrWhiteSpace($ver)) {
            $activePackageVersions[$m.PackageId] = $ver
            $shortKey = if ($m.PackageId -match '^[^-]+-(.+)$') { $Matches[1] } else { $m.PackageId }
            $activeShortVersions[$shortKey] = $ver
        }
    }

    $sourceLabel = if ($m.Backend -ieq 'Thunderstore') { 'Thunderstore' } elseif ($m.Backend -ieq 'Hexium') { 'Hexium' } else { 'Local' }
    $cats = @()
    if ($catalogs.ContainsKey($sourceLabel) -and $catalogs[$sourceLabel].ContainsKey($m.PackageId)) {
        $cats = $catalogs[$sourceLabel][$m.PackageId].ToArray()
    } elseif ($sourceLabel -eq 'Local') {
        foreach ($srcTry in @('Thunderstore', 'Hexium')) {
            if ($catalogs.ContainsKey($srcTry) -and $catalogs[$srcTry].ContainsKey($m.PackageId)) {
                $cats = $catalogs[$srcTry][$m.PackageId].ToArray()
                $sourceLabel = $srcTry
                break
            }
        }
    }

    $decision = Classify-ModByCategories `
        -Categories $cats `
        -SourceLabel $sourceLabel `
        -PackageId $m.PackageId `
        -DisplayName $splitInfo.DisplayName `
        -FullName $m.FullName `
        -ForceClientSet $forceClientSet

    # Проверка реальных проблем: пустая/повреждённая папка или отсутствующие/устаревшие зависимости из manifest.json
    $issues = New-Object System.Collections.Generic.List[string]
    if ($decision.ServerAction -eq 'Installed') {
        if ($modDirs.Count -eq 0) {
            $issues.Add('Папка мода отсутствует или повреждена')
        } else {
            $hasPayloadFile = $false
            foreach ($md in $modDirs) {
                $allFiles = @(Get-ChildItem -LiteralPath $md -Recurse -File -Force -ErrorAction SilentlyContinue)
                foreach ($f in $allFiles) {
                    if ($f.Name -notmatch '^(manifest\.json|icon\.png|README(\.md|\.txt)?|LICENSE(\.md|\.txt)?|CHANGELOG(\.md|\.txt)?)$') {
                        $hasPayloadFile = $true
                        break
                    }
                }
                if ($hasPayloadFile) { break }
            }
            if (-not $hasPayloadFile) {
                $issues.Add('Папка мода пуста или повреждена')
            }
        }
    }

    if ($decision.ServerAction -eq 'Installed' -and $null -ne $manifestObj -and $manifestObj.PSObject.Properties['dependencies'] -and $null -ne $manifestObj.dependencies) {
        foreach ($depRaw in @($manifestObj.dependencies)) {
            $depStr = [string]$depRaw
            if ([string]::IsNullOrWhiteSpace($depStr)) { continue }
            $depId = $depStr
            $depVer = ''
            if ($depStr -match '^(?<id>.+?)-(?<ver>\d+\.\d+\.\d+(?:\.\d+)?)$') {
                $depId = $Matches['id']
                $depVer = $Matches['ver']
            }
            $depShort = if ($depId -match '^[^-]+-(.+)$') { $Matches[1] } else { $depId }

            $installedVer = $null
            if ($activePackageVersions.ContainsKey($depId)) {
                $installedVer = $activePackageVersions[$depId]
            } elseif ($activeShortVersions.ContainsKey($depShort)) {
                $installedVer = $activeShortVersions[$depShort]
            }

            if ($null -eq $installedVer) {
                $issues.Add("Отсутствует зависимость: $depId" + $(if ($depVer) { " (>= $depVer)" } else { '' }))
            } elseif (-not [string]::IsNullOrWhiteSpace($depVer) -and -not [string]::IsNullOrWhiteSpace($installedVer)) {
                if ((Compare-ModVersion -InstalledVer $installedVer -RequiredVer $depVer) -lt 0) {
                    $issues.Add("Требуется $depId >= $depVer (установлена $installedVer)")
                }
            }
        }
    }

    $issueMsg = ($issues -join '; ')
    $rec = [PSCustomObject]@{
        DisplayName      = $splitInfo.DisplayName
        Author           = $splitInfo.Author
        PackageId        = $m.PackageId
        FullName         = $m.FullName
        Version          = $ver
        Source           = $sourceLabel
        Scope            = $decision.Scope
        ServerAction     = $decision.ServerAction
        IssueMessage     = $issueMsg
        HasConfigFile    = $false
        ConfigFileName   = ''
        IsInternalBridge = $false
        ModDirs          = $modDirs.ToArray()
    }

    $userModsReport.Add($rec)
    if ($rec.ServerAction -eq 'SkippedClient') {
        $null = $excludedModIds.Add($m.PackageId)
        $skippedClientReport.Add($rec)
    } else {
        $installedMods.Add($rec)
    }
    if (-not [string]::IsNullOrWhiteSpace($rec.IssueMessage)) {
        $realIssuesReport.Add($rec)
    }
}

# ==============================================================================
# 5. Безопасное зеркалирование core, plugins, patchers и config в server_bepinex
# ==============================================================================
$managedSubDirs = @('core', 'plugins', 'patchers', 'config')
if (-not (Test-Path -LiteralPath $TargetDir)) {
    $null = New-Item -ItemType Directory -Path $TargetDir -Force
}
foreach ($sub in $managedSubDirs) {
    $dstSub = Join-Path $TargetDir $sub
    if (-not (Test-Path -LiteralPath $dstSub)) {
        $null = New-Item -ItemType Directory -Path $dstSub -Force
    }
}

# Карта ожидаемых файлов: относительный путь внутри TargetDir -> полный путь исходного файла
$expectedFiles = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)

function Add-SourceTreeToExpected {
    param(
        [string]$SourceRoot,
        [string]$RelativePrefix,
        [System.Collections.Generic.Dictionary[string,string]]$ExpectedMap
    )
    if (-not (Test-Path -LiteralPath $SourceRoot)) { return }
    $srcNorm = $SourceRoot.TrimEnd('\', '/')
    Get-ChildItem -LiteralPath $SourceRoot -Recurse -File -Force | ForEach-Object {
        # Пропускаем файлы с расширением .old (выключенные файлы модов)
        if ($_.Name.EndsWith('.old', [System.StringComparison]::OrdinalIgnoreCase)) { return }
        $relInside = $_.FullName.Substring($srcNorm.Length + 1)
        # Пропускаем файлы внутри папок, помеченных как *.old
        if ($relInside -match '(^|\\)[^\\]+\.old(\\|$)') { return }
        $relTarget = Join-Path $RelativePrefix $relInside
        $ExpectedMap[$relTarget] = $_.FullName
    }
}

# 5.0 Токены конфигов модов из ForceClientOnlyMods (для исключения при копировании и очистки осиротевших .cfg)
$systemCfgNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($scn in @(
    'BepInEx.cfg',
    'com.valheimservertools.panelbridge.cfg',
    'com.jotunn.jotunn.cfg',
    '_shudnal.ConditionalConfigSync.cfg',
    'com.ValheimModding.NewtonsoftJsonDetector.cfg',
    'com.ValheimModding.YamlDotNetDetector.cfg'
)) {
    $null = $systemCfgNames.Add($scn)
}

$forceClientCfgTokens = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($fcKnown in @(
    'Azumatt.FirstPersonMode',
    'Azumatt.BuildCamera',
    'Azumatt.Build_Camera_Custom_Hammers_Edition',
    'Searica.Valheim.ExtraSnapPointsMadeEasy',
    'ExtraSnapPointsMadeEasy',
    'shudnal.ConfigurationManager',
    'Smoothbrain.StartupAccelerator',
    'ZenDragon.ZenModLib',
    'Zen.ModLib',
    'Goldenrevolver.InstantlyDestroyBoatsAndCarts',
    'com.maxsch.valheim.vnei',
    'bruce.valheim.comfymods.gizmo',
    'com.Kadrio.RecipePinner',
    'ru.ivest.portalpreview',
    'item_stand_all_items'
)) {
    $tokKnown = Normalize-Token $fcKnown
    if ($tokKnown.Length -ge 4) { $null = $forceClientCfgTokens.Add($tokKnown) }
}
foreach ($fcRec in $skippedClientReport) {
    foreach ($rawCand in @($fcRec.PackageId, $fcRec.DisplayName)) {
        $tk = Normalize-Token $rawCand
        if ($tk.Length -ge 4) { $null = $forceClientCfgTokens.Add($tk) }
    }
    if ($fcRec.PackageId -match '^[^-]+-(.+)$') {
        $tkShort = Normalize-Token $Matches[1]
        if ($tkShort.Length -ge 4) { $null = $forceClientCfgTokens.Add($tkShort) }
    }
    foreach ($md in $fcRec.ModDirs) {
        Get-ChildItem -LiteralPath $md -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
            $tkDll = Normalize-Token $_.BaseName
            if ($tkDll.Length -ge 4) { $null = $forceClientCfgTokens.Add($tkDll) }
        }
    }
}

function Test-IsForceClientConfigFile {
    param(
        [string]$FileName,
        [string]$FullPath = ''
    )
    if ($systemCfgNames.Contains($FileName)) { return $false }
    if ($forceClientCfgTokens.Count -eq 0) { return $false }
    $baseTok = Normalize-Token ([System.IO.Path]::GetFileNameWithoutExtension($FileName))
    $nameTok = ''
    $guidTok = ''
    if (-not [string]::IsNullOrWhiteSpace($FullPath) -and (Test-Path -LiteralPath $FullPath)) {
        try {
            $headLines = @(Get-Content -LiteralPath $FullPath -TotalCount 4 -Encoding UTF8 -ErrorAction SilentlyContinue)
            foreach ($hl in $headLines) {
                if ($hl -match 'created by plugin\s+(.+?)\s+v[\d\.]') { $nameTok = Normalize-Token $Matches[1].Trim() }
                if ($hl -match 'Plugin GUID:\s*(.+)$') { $guidTok = Normalize-Token $Matches[1].Trim() }
            }
        } catch { }
    }
    foreach ($candTok in @($baseTok, $nameTok, $guidTok)) {
        if ([string]::IsNullOrWhiteSpace($candTok)) { continue }
        if ($forceClientCfgTokens.Contains($candTok)) { return $true }
        foreach ($fcTok in $forceClientCfgTokens) {
            if ($fcTok.Length -ge 8 -and ($candTok.Contains($fcTok) -or ($candTok.Length -ge 8 -and $fcTok.Contains($candTok)))) {
                return $true
            }
        }
    }
    return $false
}

# 5.1 core зеркалируется целиком, config - без .cfg файлов модов из ForceClientOnlyMods (с пропуском *.old)
Add-SourceTreeToExpected -SourceRoot (Join-Path $sourceBepInEx 'core') -RelativePrefix 'core' -ExpectedMap $expectedFiles
Add-SourceTreeToExpected -SourceRoot (Join-Path $sourceBepInEx 'config') -RelativePrefix 'config' -ExpectedMap $expectedFiles
$cfgKeysToSkip = @($expectedFiles.Keys | Where-Object {
    $_.StartsWith('config\', [System.StringComparison]::OrdinalIgnoreCase) -and $_.EndsWith('.cfg', [System.StringComparison]::OrdinalIgnoreCase)
})
foreach ($ck in $cfgKeysToSkip) {
    $cfgNameOnly = Split-Path -Path $ck -Leaf
    if (Test-IsForceClientConfigFile -FileName $cfgNameOnly -FullPath $expectedFiles[$ck]) {
        $null = $expectedFiles.Remove($ck)
    }
}

# 5.2 plugins и patchers зеркалируются с фильтрацией выключенных и Client-side only модов
$untrackedReported = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($sub in @('plugins', 'patchers')) {
    $srcSub = Join-Path $sourceBepInEx $sub
    if (-not (Test-Path -LiteralPath $srcSub)) { continue }

    Get-ChildItem -LiteralPath $srcSub -Force | ForEach-Object {
        $item = $_
        # Пропускаем отключённые элементы (*.old)
        if ($item.Name.EndsWith('.old', [System.StringComparison]::OrdinalIgnoreCase)) { return }

        if ($item.PSIsContainer) {
            if ($excludedModIds.Contains($item.Name)) {
                return
            }
            # Проверяем, есть ли эта папка в базе Gale; если нет - оставляем молча если это _ValheimPanelBridge
            if ($item.Name -ieq '_ValheimPanelBridge') { return }
            Add-SourceTreeToExpected -SourceRoot $item.FullName -RelativePrefix (Join-Path $sub $item.Name) -ExpectedMap $expectedFiles
        } else {
            $key = "$sub\$($item.Name)"
            $expectedFiles[$key] = $item.FullName
        }
    }
}

# 5.3 Копируем новые/изменённые файлы (для config\*.cfg сохраняем более свежие локальные правки из GUI-редактора)
$filesCopied = 0
$filesUnchanged = 0
$filesRemoved = 0

foreach ($kv in $expectedFiles.GetEnumerator()) {
    $relPath = $kv.Key
    $srcPath = $kv.Value
    $dstPath = Join-Path $TargetDir $relPath
    $dstParent = Split-Path -Path $dstPath -Parent
    if (-not (Test-Path -LiteralPath $dstParent)) {
        $null = New-Item -ItemType Directory -Path $dstParent -Force
    }

    $needCopy = $true
    if (Test-Path -LiteralPath $dstPath) {
        $srcInfo = Get-Item -LiteralPath $srcPath
        $dstInfo = Get-Item -LiteralPath $dstPath
        $isConfigCfg = $relPath.StartsWith('config\', [System.StringComparison]::OrdinalIgnoreCase) -and $relPath.EndsWith('.cfg', [System.StringComparison]::OrdinalIgnoreCase)
        if ($isConfigCfg -and $dstInfo.LastWriteTimeUtc -gt $srcInfo.LastWriteTimeUtc.AddSeconds(2.0)) {
            # Не перезаписываем конфиг, изменённый пользователем в редакторе .cfg
            $needCopy = $false
        } else {
            $timeDiff = [Math]::Abs(($srcInfo.LastWriteTimeUtc - $dstInfo.LastWriteTimeUtc).TotalSeconds)
            if ($srcInfo.Length -eq $dstInfo.Length -and $timeDiff -lt 2.0) {
                $needCopy = $false
            }
        }
    }

    if ($needCopy) {
        Copy-Item -LiteralPath $srcPath -Destination $dstPath -Force
        $filesCopied++
    } else {
        $filesUnchanged++
    }
}

# 5.4 Удаляем лишние файлы и опустевшие папки внутри управляемых подпапок (core, plugins, patchers, config)
# Встроенный чисто серверный мост _ValheimPanelBridge и пользовательские .cfg в config\ защищены от очистки.
$protectedPrefixList = @(
    'plugins\_ValheimPanelBridge\',
    'config\ValheimPanelBridge',
    'config\com.valheimservertools.panelbridge'
)

function Test-IsProtectedTargetPath {
    param([string]$RelativePath)
    if ([string]::IsNullOrWhiteSpace($RelativePath)) { return $false }
    $norm = $RelativePath.Replace('/', '\')
    if ($norm -ieq 'plugins\_ValheimPanelBridge') { return $true }
    if ($norm.StartsWith('config\', [System.StringComparison]::OrdinalIgnoreCase) -and $norm.EndsWith('.cfg', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    foreach ($pref in $protectedPrefixList) {
        if ($norm.StartsWith($pref, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

$targetNorm = $TargetDir.TrimEnd('\', '/')
foreach ($sub in $managedSubDirs) {
    $dstSub = Join-Path $TargetDir $sub
    if (-not (Test-Path -LiteralPath $dstSub)) { continue }

    Get-ChildItem -LiteralPath $dstSub -Recurse -File -Force | ForEach-Object {
        $rel = $_.FullName.Substring($targetNorm.Length + 1)
        if (Test-IsProtectedTargetPath $rel) { return }
        if (-not $expectedFiles.ContainsKey($rel)) {
            Remove-Item -LiteralPath $_.FullName -Force
            $filesRemoved++
        }
    }

    # Удаляем опустевшие подпапки снизу вверх
    $dirs = @(Get-ChildItem -LiteralPath $dstSub -Recurse -Directory -Force | Sort-Object { $_.FullName.Length } -Descending)
    foreach ($d in $dirs) {
        $relDir = $d.FullName.Substring($targetNorm.Length + 1)
        if (Test-IsProtectedTargetPath $relDir) { continue }
        $children = @(Get-ChildItem -LiteralPath $d.FullName -Force)
        if ($children.Count -eq 0) {
            Remove-Item -LiteralPath $d.FullName -Force
        }
    }
}

$bridgeDllPath = Join-Path $TargetDir 'plugins\_ValheimPanelBridge\ValheimPanelBridge.dll'
if (-not (Test-Path -LiteralPath $bridgeDllPath)) {
    $bridgeCandidates = @(
        (Join-Path $scriptBase 'ValheimPanelBridge.dll'),
        (Join-Path $scriptBase 'bridge\ValheimPanelBridge.dll'),
        (Join-Path $scriptBase '_ValheimPanelBridge\ValheimPanelBridge.dll')
    )
    foreach ($cand in $bridgeCandidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            try {
                $bridgeDir = Split-Path -Path $bridgeDllPath -Parent
                if (-not (Test-Path -LiteralPath $bridgeDir)) {
                    $null = New-Item -ItemType Directory -Path $bridgeDir -Force
                }
                Copy-Item -LiteralPath $cand -Destination $bridgeDllPath -Force
                Write-Host "[OK] Автоматически установлен служебный модуль: $cand -> $bridgeDllPath" -ForegroundColor Cyan
                break
            } catch {
                Write-Host "[WARN] Не удалось скопировать ValheimPanelBridge.dll из ${cand}: $($_.Exception.Message)" -ForegroundColor Yellow
            }
        }
    }
}
$bridgePresent = Test-Path -LiteralPath $bridgeDllPath

# ==============================================================================
# 5.5 Сопоставление .cfg файлов в server_bepinex\config с серверными модами
# ==============================================================================
$cfgIndex = New-Object System.Collections.Generic.List[object]
$targetConfigDir = Join-Path $TargetDir 'config'
if (Test-Path -LiteralPath $targetConfigDir) {
    Get-ChildItem -LiteralPath $targetConfigDir -Filter '*.cfg' -File -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.Name -ieq 'BepInEx.cfg' -or $_.Name -ieq 'com.valheimservertools.panelbridge.cfg' -or $_.Name -ieq 'com.jotunn.jotunn.cfg' -or $_.Name -ieq '_shudnal.ConditionalConfigSync.cfg') { return }
        $headerName = ''
        $headerGuid = ''
        try {
            $headLines = @(Get-Content -LiteralPath $_.FullName -TotalCount 4 -Encoding UTF8 -ErrorAction SilentlyContinue)
            foreach ($hl in $headLines) {
                if ($hl -match 'created by plugin\s+(.+?)\s+v[\d\.]') { $headerName = $Matches[1].Trim() }
                if ($hl -match 'Plugin GUID:\s*(.+)$') { $headerGuid = $Matches[1].Trim() }
            }
        } catch { }
        $cfgIndex.Add([PSCustomObject]@{
            FileName   = $_.Name
            BaseTok    = (Normalize-Token $_.BaseName)
            NameTok    = (Normalize-Token $headerName)
            GuidTok    = (Normalize-Token $headerGuid)
        })
    }
}

foreach ($modRec in $installedMods) {
    $tokens = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $null = $tokens.Add((Normalize-Token $modRec.DisplayName))
    $null = $tokens.Add((Normalize-Token $modRec.PackageId))
    $shortPart = if ($modRec.PackageId -match '^[^-]+-(.+)$') { $Matches[1] } else { $modRec.PackageId }
    $null = $tokens.Add((Normalize-Token $shortPart))
    foreach ($md in $modRec.ModDirs) {
        Get-ChildItem -LiteralPath $md -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
            $null = $tokens.Add((Normalize-Token $_.BaseName))
        }
    }

    $matchedCfg = ''
    foreach ($c in $cfgIndex) {
        if (($c.NameTok -and $tokens.Contains($c.NameTok)) -or ($c.GuidTok -and $tokens.Contains($c.GuidTok))) {
            $matchedCfg = $c.FileName
            break
        }
    }
    if (-not $matchedCfg) {
        foreach ($c in $cfgIndex) {
            foreach ($tk in $tokens) {
                if ($tk.Length -ge 5 -and ($c.BaseTok.Contains($tk) -or ($c.NameTok -and $c.NameTok.Contains($tk)) -or ($c.GuidTok -and $c.GuidTok.Contains($tk)))) {
                    $matchedCfg = $c.FileName
                    break
                }
            }
            if ($matchedCfg) { break }
        }
    }
    if ($matchedCfg) {
        $modRec.HasConfigFile = $true
        $modRec.ConfigFileName = $matchedCfg
    }
}

# ==============================================================================
# 5.6 Безопасная очистка осиротевших .cfg для модов из ForceClientOnlyMods
# ==============================================================================
$protectedActiveCfgs = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($scn in $systemCfgNames) { $null = $protectedActiveCfgs.Add($scn) }
foreach ($modRec in $installedMods) {
    if (-not [string]::IsNullOrWhiteSpace($modRec.ConfigFileName)) {
        $null = $protectedActiveCfgs.Add($modRec.ConfigFileName)
    }
}

$orphanedCfgMoved = 0
if (Test-Path -LiteralPath $targetConfigDir) {
    $orphanBackupDir = Join-Path $scriptBase '.cache\orphaned_configs_backup'
    $stamp = (Get-Date).ToString('yyyyMMdd_HHmmss')
    Get-ChildItem -LiteralPath $targetConfigDir -Filter '*.cfg' -File -ErrorAction SilentlyContinue | ForEach-Object {
        if ($protectedActiveCfgs.Contains($_.Name)) { return }
        if (Test-IsForceClientConfigFile -FileName $_.Name -FullPath $_.FullName) {
            if (-not (Test-Path -LiteralPath $orphanBackupDir)) {
                $null = New-Item -ItemType Directory -Path $orphanBackupDir -Force
            }
            $backupPath = Join-Path $orphanBackupDir ("{0}_{1}" -f $stamp, $_.Name)
            Move-Item -LiteralPath $_.FullName -Destination $backupPath -Force
            $orphanedCfgMoved++
            Write-Host ("[CLEAN] Перенесён осиротевший клиентский конфиг: {0} -> .cache\orphaned_configs_backup\" -f $_.Name) -ForegroundColor DarkYellow
        }
    }
}

# ==============================================================================
# 6. Итоговый отчёт на русском (0 ложных предупреждений)
# ==============================================================================
Write-Host ''
Write-Host '--- Отчёт синхронизации модов ---' -ForegroundColor Cyan

Write-Host ("[OK] Установлено на сервер ({0}):" -f $installedMods.Count) -ForegroundColor Green
if ($installedMods.Count -eq 0) {
    Write-Host '     (нет)'
} else {
    foreach ($item in $installedMods) {
        $scopeRu = if ($item.Scope -eq 'Library') { 'Библиотека' } else { 'Сервер и клиент' }
        Write-Host ("     + {0} [{1}] - {2}" -f $item.PackageId, $item.Source, $scopeRu) -ForegroundColor Green
    }
}

Write-Host ("[SKIP] Пропущено как только клиентские ({0}):" -f $skippedClientReport.Count) -ForegroundColor DarkGray
if ($skippedClientReport.Count -eq 0) {
    Write-Host '     (нет)'
} else {
    foreach ($item in $skippedClientReport) {
        Write-Host ("     - {0} [{1}] - только клиент" -f $item.PackageId, $item.Source) -ForegroundColor DarkGray
    }
}

if ($disabledMods.Count -gt 0) {
    Write-Host ("[OFF] Выключены в профиле Gale ({0}):" -f $disabledMods.Count) -ForegroundColor DarkYellow
    foreach ($item in $disabledMods) {
        Write-Host ("     x {0} [{1}]" -f $item.PackageId, $item.Backend) -ForegroundColor DarkYellow
    }
}

Write-Host ("[WARN] Реальные проблемы зависимостей/целостности ({0}):" -f $realIssuesReport.Count) -ForegroundColor $(if ($realIssuesReport.Count -gt 0) { 'Yellow' } else { 'Green' })
if ($realIssuesReport.Count -eq 0) {
    Write-Host '     (нет)'
} else {
    foreach ($item in $realIssuesReport) {
        Write-Host ("     ! {0} [{1}] - {2}" -f $item.PackageId, $item.Source, $item.IssueMessage) -ForegroundColor Yellow
    }
}

Write-Host ''
if ($bridgePresent) {
    Write-Host '[OK] Встроенный серверный мост _ValheimPanelBridge сохранён (защищён от очистки).' -ForegroundColor Cyan
}
Write-Host ("Файлы в server_bepinex: обновлено/скопировано = {0}, без изменений = {1}, удалено лишних = {2}" -f $filesCopied, $filesUnchanged, $filesRemoved) -ForegroundColor Cyan
Write-Host '============================================================' -ForegroundColor Cyan

# Сохраняем структурированный JSON-отчёт и текстовый лог последнего синка для GUI-панели
try {
    $logsRoot = Join-Path $scriptBase 'logs'
    if (-not (Test-Path -LiteralPath $logsRoot)) {
        $null = New-Item -ItemType Directory -Path $logsRoot -Force
    }

    $modsJsonList = @($userModsReport | ForEach-Object {
        [PSCustomObject]@{
            displayName      = $_.DisplayName
            author           = $_.Author
            packageId        = $_.PackageId
            fullName         = $_.FullName
            version          = $_.Version
            source           = $_.Source
            scope            = $_.Scope
            serverAction     = $_.ServerAction
            issueMessage     = $_.IssueMessage
            hasConfigFile    = [bool]$_.HasConfigFile
            configFileName   = $_.ConfigFileName
            isInternalBridge = $false
        }
    })

    $disabledJsonList = @($disabledMods | ForEach-Object {
        $sp = Split-PackageAuthorAndName -PackageId $_.PackageId
        [PSCustomObject]@{
            displayName      = $sp.DisplayName
            author           = $sp.Author
            packageId        = $_.PackageId
            fullName         = $_.FullName
            version          = $_.Version
            source           = $_.Backend
            scope            = 'Disabled'
            serverAction     = 'Disabled'
            issueMessage     = ''
            hasConfigFile    = $false
            configFileName   = ''
            isInternalBridge = $false
        }
    })

    $reportObj = [PSCustomObject]@{
        timestampUtc   = (Get-Date).ToUniversalTime().ToString('o')
        timestampLocal = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        profileDir     = $resolvedProfileDir
        targetDir      = $TargetDir
        bridgePresent  = $bridgePresent
        filesCopied    = $filesCopied
        filesUnchanged = $filesUnchanged
        filesRemoved   = $filesRemoved
        issueCount     = $realIssuesReport.Count
        internalBridge = [PSCustomObject]@{
            packageId        = '_ValheimPanelBridge'
            isInternalBridge = $true
            present          = $bridgePresent
        }
        mods           = $modsJsonList
        disabled       = $disabledJsonList
    }

    $jsonPath = Join-Path $logsRoot 'last_sync_report.json'
    $jsonText = $reportObj | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($jsonPath, $jsonText, (New-Object System.Text.UTF8Encoding($false)))

    # Текстовая сводка для вкладки "Синхронизация"
    $txtLines = New-Object System.Collections.Generic.List[string]
    $txtLines.Add("============================================================")
    $txtLines.Add("  Синхронизация модов Valheim ($($reportObj.timestampLocal))")
    $txtLines.Add("============================================================")
    $txtLines.Add("Профиль Gale : $resolvedProfileDir")
    $txtLines.Add("Целевая папка: $TargetDir")
    $txtLines.Add("Внутренний мост _ValheimPanelBridge: $(if ($bridgePresent) { 'АКТИВЕН' } else { 'НЕ НАЙДЕН' })")
    $txtLines.Add("")
    $txtLines.Add("[OK] Установлено на сервер ($($installedMods.Count)):")
    if ($installedMods.Count -eq 0) { $txtLines.Add("     (нет)") }
    else {
        foreach ($i in $installedMods) {
            $scopeRu = if ($i.Scope -eq 'Library') { 'Библиотека' } else { 'Сервер и клиент' }
            $txtLines.Add("     + $($i.DisplayName) ($($i.Author)) [$($i.Source)] - $scopeRu")
        }
    }
    $txtLines.Add("[SKIP] Только для клиента ($($skippedClientReport.Count)):")
    if ($skippedClientReport.Count -eq 0) { $txtLines.Add("     (нет)") }
    else {
        foreach ($i in $skippedClientReport) {
            $txtLines.Add("     - $($i.DisplayName) ($($i.Author)) [$($i.Source)] - не нужен серверу")
        }
    }
    if ($disabledMods.Count -gt 0) {
        $txtLines.Add("[OFF] Выключены в Gale ($($disabledMods.Count)):")
        foreach ($i in $disabledMods) { $txtLines.Add("     x $($i.PackageId) [$($i.Backend)]") }
    }
    $txtLines.Add("[WARN] Реальные проблемы ($($realIssuesReport.Count)):")
    if ($realIssuesReport.Count -eq 0) { $txtLines.Add("     (нет)") }
    else {
        foreach ($i in $realIssuesReport) {
            $txtLines.Add("     ! $($i.DisplayName) ($($i.Author)) [$($i.Source)] - $($i.IssueMessage)")
        }
    }
    $txtLines.Add("")
    $txtLines.Add("Файлы: обновлено/скопировано = $filesCopied, без изменений = $filesUnchanged, удалено лишних = $filesRemoved")
    [System.IO.File]::WriteAllText((Join-Path $logsRoot 'last_sync.log'), ($txtLines -join [Environment]::NewLine), (New-Object System.Text.UTF8Encoding($false)))
} catch {
    Write-Host "[WARN] Не удалось сохранить отчёт синхронизации: $($_.Exception.Message)" -ForegroundColor Yellow
}

# ==============================================================================
# 7. Компактный снимок состояния сборки Gale для семантического диффа [C-01]
# ==============================================================================
try {
    $snapshotsDir = Join-Path $CacheDir 'gale_snapshots'
    if (-not (Test-Path -LiteralPath $snapshotsDir)) {
        $null = New-Item -ItemType Directory -Path $snapshotsDir -Force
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

    function Get-CfgSchemaMap {
        param([string]$CfgPath)
        $schema = [ordered]@{}
        if ([string]::IsNullOrWhiteSpace($CfgPath) -or -not (Test-Path -LiteralPath $CfgPath -PathType Leaf)) {
            return $schema
        }
        try {
            $currentSection = ''
            $tempMap = New-Object 'System.Collections.Generic.Dictionary[string, System.Collections.Generic.HashSet[string]]' ([System.StringComparer]::OrdinalIgnoreCase)
            $lines = [System.IO.File]::ReadAllLines($CfgPath, [System.Text.Encoding]::UTF8)
            foreach ($rawLine in $lines) {
                $line = $rawLine.Trim()
                if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith('#') -or $line.StartsWith(';')) {
                    continue
                }
                if ($line.StartsWith('[') -and $line.EndsWith(']') -and $line.Length -gt 2) {
                    $currentSection = $line.Substring(1, $line.Length - 2).Trim()
                    if (-not $tempMap.ContainsKey($currentSection)) {
                        $tempMap[$currentSection] = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
                    }
                    continue
                }
                $eqIdx = $line.IndexOf('=')
                if ($eqIdx -gt 0) {
                    $keyName = $line.Substring(0, $eqIdx).Trim()
                    if ([string]::IsNullOrWhiteSpace($keyName)) { continue }
                    $secKey = if ([string]::IsNullOrWhiteSpace($currentSection)) { 'General' } else { $currentSection }
                    if (-not $tempMap.ContainsKey($secKey)) {
                        $tempMap[$secKey] = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
                    }
                    $null = $tempMap[$secKey].Add($keyName)
                }
            }
            foreach ($sk in ($tempMap.Keys | Sort-Object)) {
                $schema[$sk] = @($tempMap[$sk] | Sort-Object)
            }
        } catch { }
        return $schema
    }

    function Test-IsAuxiliaryDll {
        param(
            [string]$DllName,
            [string]$PackageId
        )
        $lowName = $DllName.ToLowerInvariant()
        $lowPkg = $PackageId.ToLowerInvariant()
        if ($lowName.StartsWith('unity.') -or $lowName.StartsWith('system.') -or $lowName.StartsWith('microsoft.') -or $lowName.StartsWith('mono.')) {
            return $true
        }
        if ($lowName -eq '0harmony.dll' -or $lowName -eq 'harmony.dll') {
            return $true
        }
        if ($lowName.EndsWith('detector.dll')) {
            return $true
        }
        if ($lowName -eq 'newtonsoft.json.dll' -and $lowPkg -notmatch 'jsondotnet') {
            return $true
        }
        if ($lowName -eq 'yamldotnet.dll' -and $lowPkg -notmatch 'yamldotnet') {
            return $true
        }
        return $false
    }

    # Индексируем также конфиги в профиле Gale, чтобы видеть схему .cfg и клиентских модов
    $galeCfgIndex = New-Object System.Collections.Generic.List[object]
    $galeConfigDir = Join-Path $sourceBepInEx 'config'
    if (Test-Path -LiteralPath $galeConfigDir) {
        Get-ChildItem -LiteralPath $galeConfigDir -Filter '*.cfg' -File -ErrorAction SilentlyContinue | ForEach-Object {
            if ($_.Name -ieq 'BepInEx.cfg' -or $_.Name -ieq 'com.valheimservertools.panelbridge.cfg' -or $_.Name -ieq 'com.jotunn.jotunn.cfg' -or $_.Name -ieq '_shudnal.ConditionalConfigSync.cfg') { return }
            $hName = ''
            $hGuid = ''
            try {
                $hlAll = @(Get-Content -LiteralPath $_.FullName -TotalCount 4 -Encoding UTF8 -ErrorAction SilentlyContinue)
                foreach ($hl in $hlAll) {
                    if ($hl -match 'created by plugin\s+(.+?)\s+v[\d\.]') { $hName = $Matches[1].Trim() }
                    if ($hl -match 'Plugin GUID:\s*(.+)$') { $hGuid = $Matches[1].Trim() }
                }
            } catch { }
            $galeCfgIndex.Add([PSCustomObject]@{
                FileName = $_.Name
                FullPath = $_.FullName
                BaseTok  = (Normalize-Token $_.BaseName)
                NameTok  = (Normalize-Token $hName)
                GuidTok  = (Normalize-Token $hGuid)
            })
        }
    }

    $snapMods = New-Object System.Collections.Generic.List[object]
    $fpLines = New-Object System.Collections.Generic.List[string]

    foreach ($rec in ($userModsReport | Sort-Object { $_.PackageId.ToLowerInvariant() })) {
        $dllEntries = New-Object System.Collections.Generic.List[object]
        $seenDllPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

        foreach ($md in $rec.ModDirs) {
            if (-not (Test-Path -LiteralPath $md -PathType Container)) { continue }
            $foundDlls = @(Get-ChildItem -LiteralPath $md -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue | Sort-Object Name)
            foreach ($df in $foundDlls) {
                if ($df.Name.EndsWith('.old', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                if (-not $seenDllPaths.Add($df.FullName)) { continue }
                $isAux = Test-IsAuxiliaryDll -DllName $df.Name -PackageId $rec.PackageId
                $dllEntries.Add([PSCustomObject]@{
                    name        = $df.Name
                    sha256      = (Get-FileSha256Hex -Path $df.FullName)
                    sizeBytes   = [long]$df.Length
                    isAuxiliary = [bool]$isAux
                })
            }
        }

        # Выбор основной DLL: приоритет не-служебной DLL с совпадением имени/наибольшим размером
        $nonAux = @($dllEntries | Where-Object { -not $_.isAuxiliary })
        $hasNonAux = ($nonAux.Count -gt 0)
        $pool = if ($hasNonAux) { @($nonAux) } else { @($dllEntries) }
        $pool = @($pool)
        $primaryDll = ''
        $primarySha = ''
        if ($pool.Count -gt 0) {
            $rawShortTok = if ($rec.PackageId -match '^[^-]+-(.+)$') { $Matches[1] } else { $rec.PackageId }
            $shortTok = Normalize-Token $rawShortTok
            $bestDll = $pool | Sort-Object `
                @{ Expression = { if ($shortTok -and (Normalize-Token ([System.IO.Path]::GetFileNameWithoutExtension($_.name))).Contains($shortTok)) { 0 } else { 1 } } }, `
                @{ Expression = { $_.sizeBytes }; Descending = $true }, `
                @{ Expression = { $_.name } } | Select-Object -First 1
            if ($null -ne $bestDll) {
                $primaryDll = $bestDll.name
                $primarySha = $bestDll.sha256
            }
        }

        # Определяем .cfg файл и его схему секций/ключей
        $cfgFileName = [string]$rec.ConfigFileName
        $cfgFullPath = ''
        if (-not [string]::IsNullOrWhiteSpace($cfgFileName)) {
            $candSrv = Join-Path $targetConfigDir $cfgFileName
            $candGale = Join-Path $galeConfigDir $cfgFileName
            if (Test-Path -LiteralPath $candSrv -PathType Leaf) { $cfgFullPath = $candSrv }
            elseif (Test-Path -LiteralPath $candGale -PathType Leaf) { $cfgFullPath = $candGale }
        } else {
            $toks = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
            $null = $toks.Add((Normalize-Token $rec.DisplayName))
            $null = $toks.Add((Normalize-Token $rec.PackageId))
            $spShort = if ($rec.PackageId -match '^[^-]+-(.+)$') { $Matches[1] } else { $rec.PackageId }
            $null = $toks.Add((Normalize-Token $spShort))
            foreach ($de in $dllEntries) {
                $null = $toks.Add((Normalize-Token ([System.IO.Path]::GetFileNameWithoutExtension($de.name))))
            }
            foreach ($gc in $galeCfgIndex) {
                if (($gc.NameTok -and $toks.Contains($gc.NameTok)) -or ($gc.GuidTok -and $toks.Contains($gc.GuidTok))) {
                    $cfgFileName = $gc.FileName
                    $cfgFullPath = $gc.FullPath
                    break
                }
            }
            if ([string]::IsNullOrWhiteSpace($cfgFullPath)) {
                foreach ($gc in $galeCfgIndex) {
                    foreach ($tk in $toks) {
                        if ($tk.Length -ge 5 -and ($gc.BaseTok.Contains($tk) -or ($gc.NameTok -and $gc.NameTok.Contains($tk)) -or ($gc.GuidTok -and $gc.GuidTok.Contains($tk)))) {
                            $cfgFileName = $gc.FileName
                            $cfgFullPath = $gc.FullPath
                            break
                        }
                    }
                    if (-not [string]::IsNullOrWhiteSpace($cfgFullPath)) { break }
                }
            }
        }

        $cfgSchema = Get-CfgSchemaMap -CfgPath $cfgFullPath
        $cfgKeySig = @()
        foreach ($sec in $cfgSchema.Keys) {
            $cfgKeySig += ("{0}:{1}" -f $sec, (@($cfgSchema[$sec]) -join ','))
        }

        $dllHashesOut = @($dllEntries | Where-Object { (-not $_.isAuxiliary) -or (-not $hasNonAux) } | ForEach-Object {
            [PSCustomObject]@{
                name      = $_.name
                sha256    = $_.sha256
                sizeBytes = $_.sizeBytes
            }
        })

        $snapMods.Add([PSCustomObject]@{
            packageId      = $rec.PackageId
            fullName       = $rec.FullName
            displayName    = $rec.DisplayName
            author         = $rec.Author
            version        = $rec.Version
            source         = $rec.Source
            scope          = $rec.Scope
            serverAction   = $rec.ServerAction
            primaryDll     = $primaryDll
            primaryDllHash = $primarySha
            dlls           = $dllHashesOut
            configFileName = $cfgFileName
            cfgSchema      = $cfgSchema
        })

        $dllSig = (@($dllHashesOut | ForEach-Object { "$($_.name)=$($_.sha256)" }) -join ';')
        $fpLines.Add("$($rec.PackageId)|$($rec.FullName)|$($rec.Version)|$($rec.Source)|$($rec.Scope)|$($rec.ServerAction)|$dllSig|$($cfgKeySig -join ';')")
    }

    $shaFp = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fpBytes = [System.Text.Encoding]::UTF8.GetBytes(($fpLines -join "`n"))
        $snapshotFingerprint = ([System.BitConverter]::ToString($shaFp.ComputeHash($fpBytes))).Replace('-', '').ToLowerInvariant()
    } finally {
        $shaFp.Dispose()
    }

    $nowUtc = (Get-Date).ToUniversalTime()
    $nowLocal = Get-Date
    $snapStamp = $nowLocal.ToString('yyyyMMdd_HHmmss')
    $snapshotObj = [ordered]@{
        schemaVersion  = 1
        snapshotId     = "snapshot_$snapStamp"
        timestampUtc   = $nowUtc.ToString('o')
        timestampLocal = $nowLocal.ToString('yyyy-MM-dd HH:mm:ss')
        profileDir     = [string]$resolvedProfileDir
        targetDir      = [string]$TargetDir
        fingerprint    = [string]$snapshotFingerprint
        modCount       = [int]$snapMods.Count
        mods           = $snapMods.ToArray()
    }

    $latestPath = Join-Path $snapshotsDir 'latest.json'
    $previousPath = Join-Path $snapshotsDir 'previous.json'
    $existingLatestFp = ''
    if (Test-Path -LiteralPath $latestPath -PathType Leaf) {
        try {
            $oldLatest = Get-Content -LiteralPath $latestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($oldLatest -and $oldLatest.PSObject.Properties['fingerprint']) {
                $existingLatestFp = [string]$oldLatest.fingerprint
            }
        } catch { }
    }

    $existingSnapshots = @(Get-ChildItem -LiteralPath $snapshotsDir -Filter 'snapshot_*.json' -File -ErrorAction SilentlyContinue)
    $stateChanged = ([string]::IsNullOrWhiteSpace($existingLatestFp) -or ($existingLatestFp -ne $snapshotFingerprint))
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $snapshotJson = $snapshotObj | ConvertTo-Json -Depth 8

    if ($stateChanged) {
        if (Test-Path -LiteralPath $latestPath -PathType Leaf) {
            Copy-Item -LiteralPath $latestPath -Destination $previousPath -Force
        }
        $snapFilePath = Join-Path $snapshotsDir ("snapshot_{0}.json" -f $snapStamp)
        [System.IO.File]::WriteAllText($snapFilePath, $snapshotJson, $utf8NoBom)
        [System.IO.File]::WriteAllText($latestPath, $snapshotJson, $utf8NoBom)
        Write-Host ("[SNAP] Сохранён снимок Gale: .cache\gale_snapshots\snapshot_{0}.json ({1} пакетов)" -f $snapStamp, $snapMods.Count) -ForegroundColor DarkCyan
    } elseif ($existingSnapshots.Count -eq 0) {
        $snapFilePath = Join-Path $snapshotsDir ("snapshot_{0}.json" -f $snapStamp)
        [System.IO.File]::WriteAllText($snapFilePath, $snapshotJson, $utf8NoBom)
        [System.IO.File]::WriteAllText($latestPath, $snapshotJson, $utf8NoBom)
        Write-Host ("[SNAP] Создан базовый снимок Gale: .cache\gale_snapshots\snapshot_{0}.json ({1} пакетов)" -f $snapStamp, $snapMods.Count) -ForegroundColor DarkCyan
    } else {
        Write-Host "[SNAP] Состав, версии, хэши DLL и схемы .cfg не изменились - previous.json сохранён." -ForegroundColor DarkGray
    }

    # Ротация: оставляем максимум 15 последних снимков snapshot_*.json
    $allSnaps = @(Get-ChildItem -LiteralPath $snapshotsDir -Filter 'snapshot_*.json' -File -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
    if ($allSnaps.Count -gt 15) {
        $toDelete = $allSnaps | Select-Object -Skip 15
        foreach ($oldSnap in $toDelete) {
            Remove-Item -LiteralPath $oldSnap.FullName -Force -ErrorAction SilentlyContinue
        }
    }
} catch {
    Write-Host "[WARN] Не удалось сохранить снимок Gale: $($_.Exception.Message) (строка $($_.InvocationInfo.ScriptLineNumber))" -ForegroundColor Yellow
}

exit 0
