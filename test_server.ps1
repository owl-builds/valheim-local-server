<#
.SYNOPSIS
    Сквозная автоматическая самопроверка связки start_server.bat + sync_mods.ps1 + valheim_server.exe.
.DESCRIPTION
    Запускает реальный start_server.bat (с VALHEIM_NO_RESTART=1), проверяет 5 этапов:
      1. Синхронизация модов из профиля Gale (sync_mods.ps1).
      2. Инициализация Doorstop 4 и BepInEx из .\server_bepinex и загрузка серверных плагинов.
      3. Полный подъём игрового сервера (Game server connected).
      4. Прослушивание UDP-портов PORT / PORT+1 и живой ответ по протоколу Steam A2S_INFO (с поддержкой 0x41 challenge).
      5. Штатная остановка по Ctrl+C, сохранение мира на диск и отсутствие зависших процессов.
#>
[CmdletBinding()]
param(
    [int]$StartupTimeoutSec = 120,
    [int]$ShutdownTimeoutSec = 30,
    [switch]$KeepPublicZero
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$scriptRoot = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} else {
    Split-Path -Path $MyInvocation.MyCommand.Path -Parent
}

# Встроенные .NET-хелперы (Win32 консоль/сигналы Ctrl+C + клиент протокола Valve Source Query A2S_INFO)
if (-not ([System.Management.Automation.PSTypeName]'ValheimTest.NativeConsole').Type) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ValheimTest {
    public static class NativeConsole {
        private const uint CREATE_NEW_CONSOLE = 0x00000010;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const int STARTF_USESHOWWINDOW = 0x00000001;
        private const short SW_HIDE = 0;
        private const int STD_INPUT_HANDLE = -10;
        private const ushort KEY_EVENT = 0x0001;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT_RECORD {
            [FieldOffset(0)] public ushort EventType;
            [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct KEY_EVENT_RECORD {
            [MarshalAs(UnmanagedType.Bool)] public bool bKeyDown;
            public ushort wRepeatCount;
            public ushort wVirtualKeyCode;
            public ushort wVirtualScanCode;
            public char UnicodeChar;
            public uint dwControlKeyState;
        }

        private delegate bool ConsoleCtrlDelegate(uint ctrlType);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handlerRoutine, bool add);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WriteConsoleInputW(
            IntPtr hConsoleInput,
            INPUT_RECORD[] lpBuffer,
            uint nLength,
            out uint lpNumberOfEventsWritten);

        public static int StartHiddenConsoleBatch(string batPath, string workDir, string launcherLogPath) {
            string cmdExe = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrEmpty(cmdExe)) cmdExe = @"C:\Windows\System32\cmd.exe";

            // cmd /d /s /c ""batPath" > "launcherLogPath" 2>&1"
            string cmdArgs = string.Format("\"{0}\" /d /s /c \"\"{1}\" > \"{2}\" 2>&1\"", cmdExe, batPath, launcherLogPath);
            var sb = new StringBuilder(cmdArgs);

            var si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            si.dwFlags = STARTF_USESHOWWINDOW;
            si.wShowWindow = SW_HIDE;

            PROCESS_INFORMATION pi;
            bool ok = CreateProcessW(
                null,
                sb,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_NEW_CONSOLE | CREATE_UNICODE_ENVIRONMENT,
                IntPtr.Zero,
                workDir,
                ref si,
                out pi);

            if (!ok) {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("CreateProcessW failed with Win32 error " + err);
            }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }

        // Вызывается в отдельном короткоживущем вспомогательном процессе PowerShell, чтобы не трогать консоль теста.
        public static int SendCtrlCToProcessConsole(uint targetPid) {
            FreeConsole();
            if (!AttachConsole(targetPid)) {
                return Marshal.GetLastWin32Error();
            }
            try {
                SetConsoleCtrlHandler(null, true);
                if (!GenerateConsoleCtrlEvent(0 /* CTRL_C_EVENT */, 0)) {
                    return Marshal.GetLastWin32Error();
                }
                Thread.Sleep(150);
                return 0;
            } finally {
                FreeConsole();
            }
        }

        public static int SendConfirmTerminateBatch(uint targetPid) {
            FreeConsole();
            if (!AttachConsole(targetPid)) {
                return Marshal.GetLastWin32Error();
            }
            try {
                IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
                if (hIn == IntPtr.Zero || hIn == new IntPtr(-1)) return -1;

                var records = new INPUT_RECORD[4];
                records[0] = MakeKey('N', 0x4E, true);
                records[1] = MakeKey('N', 0x4E, false);
                records[2] = MakeKey('\r', 0x0D, true);
                records[3] = MakeKey('\r', 0x0D, false);

                uint written;
                WriteConsoleInputW(hIn, records, (uint)records.Length, out written);
                Thread.Sleep(50);
                return 0;
            } finally {
                FreeConsole();
            }
        }

        private static INPUT_RECORD MakeKey(char ch, ushort vk, bool down) {
            var rec = new INPUT_RECORD();
            rec.EventType = KEY_EVENT;
            rec.KeyEvent = new KEY_EVENT_RECORD {
                bKeyDown = down,
                wRepeatCount = 1,
                wVirtualKeyCode = vk,
                wVirtualScanCode = 0,
                UnicodeChar = ch,
                dwControlKeyState = 0
            };
            return rec;
        }
    }

    public sealed class A2sInfoResult {
        public bool Success;
        public bool UsedChallenge;
        public byte Protocol;
        public string ServerName;
        public string MapName;
        public string Folder;
        public string Game;
        public ushort AppId;
        public byte Players;
        public byte MaxPlayers;
        public string Version;
        public string Error;
    }

    public static class A2sClient {
        private static readonly byte[] Header = new byte[] {
            0xFF, 0xFF, 0xFF, 0xFF, 0x54,
            0x53, 0x6F, 0x75, 0x72, 0x63, 0x65, 0x20, 0x45, 0x6E, 0x67, 0x69, 0x6E, 0x65, 0x20,
            0x51, 0x75, 0x65, 0x72, 0x79, 0x00
        };

        private static string ReadCString(byte[] data, ref int offset) {
            int start = offset;
            while (offset < data.Length && data[offset] != 0) offset++;
            string s = Encoding.UTF8.GetString(data, start, offset - start);
            if (offset < data.Length && data[offset] == 0) offset++;
            return s;
        }

        public static A2sInfoResult Query(string host, int port, int timeoutMs) {
            var res = new A2sInfoResult();
            try {
                using (var udp = new UdpClient()) {
                    udp.Client.ReceiveTimeout = timeoutMs;
                    udp.Client.SendTimeout = timeoutMs;
                    var remote = new IPEndPoint(IPAddress.Parse(host), port);

                    udp.Send(Header, Header.Length, remote);
                    IPEndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref sender);

                    // Обработка S2C_CHALLENGE (0x41)
                    if (resp != null && resp.Length >= 9 &&
                        resp[0] == 0xFF && resp[1] == 0xFF && resp[2] == 0xFF && resp[3] == 0xFF &&
                        resp[4] == 0x41) {
                        res.UsedChallenge = true;
                        byte[] withChallenge = new byte[Header.Length + 4];
                        Buffer.BlockCopy(Header, 0, withChallenge, 0, Header.Length);
                        Buffer.BlockCopy(resp, 5, withChallenge, Header.Length, 4);

                        udp.Send(withChallenge, withChallenge.Length, remote);
                        sender = new IPEndPoint(IPAddress.Any, 0);
                        resp = udp.Receive(ref sender);
                    }

                    if (resp == null || resp.Length < 6 ||
                        resp[0] != 0xFF || resp[1] != 0xFF || resp[2] != 0xFF || resp[3] != 0xFF ||
                        resp[4] != 0x49) {
                        res.Error = (resp == null) ? "Пустой UDP-ответ" : ("Неожиданный заголовок ответа: 0x" + resp[4].ToString("X2"));
                        return res;
                    }

                    int pos = 5;
                    res.Protocol = resp[pos++];
                    res.ServerName = ReadCString(resp, ref pos);
                    res.MapName = ReadCString(resp, ref pos);
                    res.Folder = ReadCString(resp, ref pos);
                    res.Game = ReadCString(resp, ref pos);
                    if (pos + 7 <= resp.Length) {
                        res.AppId = BitConverter.ToUInt16(resp, pos);
                        pos += 2;
                        res.Players = resp[pos++];
                        res.MaxPlayers = resp[pos++];
                        pos += 5; // Bots, ServerType, Environment, Visibility, VAC
                        if (pos < resp.Length) {
                            res.Version = ReadCString(resp, ref pos);
                        }
                    }
                    res.Success = true;
                    return res;
                }
            } catch (Exception ex) {
                res.Error = ex.Message;
                return res;
            }
        }
    }
}
'@
}

function Read-SharedText {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    try {
        $fs = New-Object System.IO.FileStream(
            $Path,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read,
            ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
        )
        try {
            $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8, $true)
            try { return $sr.ReadToEnd() } finally { $sr.Dispose() }
        } finally {
            $fs.Dispose()
        }
    } catch {
        return ''
    }
}

function Normalize-ModToken {
    param([string]$Name)
    if ([string]::IsNullOrWhiteSpace($Name)) { return '' }
    return (($Name -replace '[^a-zA-Z0-9]', '').ToLowerInvariant())
}

function Invoke-ConsoleSignalHelper {
    param(
        [ValidateSet('CtrlC', 'ConfirmY')]
        [string]$Action,
        [int]$TargetPid
    )
    $methodCall = if ($Action -eq 'CtrlC') { 'SendCtrlCToProcessConsole' } else { 'SendConfirmTerminateBatch' }
    # Выполняем AttachConsole + GenerateConsoleCtrlEvent в изолированном дочернем процессе PowerShell,
    # чтобы никогда не послать Ctrl+C в консоль самого test_server.ps1.
    $helperCode = @"
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;
public static class SigHelper {
    private const int STD_INPUT_HANDLE = -10;
    private const ushort KEY_EVENT = 0x0001;
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT_RECORD {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct KEY_EVENT_RECORD {
        [MarshalAs(UnmanagedType.Bool)] public bool bKeyDown;
        public ushort wRepeatCount;
        public ushort wVirtualKeyCode;
        public ushort wVirtualScanCode;
        public char UnicodeChar;
        public uint dwControlKeyState;
    }
    private delegate bool ConsoleCtrlDelegate(uint ctrlType);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate h, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint e, uint g);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WriteConsoleInputW(IntPtr h, INPUT_RECORD[] b, uint len, out uint w);

    public static int SendCtrlCToProcessConsole(uint pid) {
        FreeConsole();
        if (!AttachConsole(pid)) return Marshal.GetLastWin32Error();
        try {
            SetConsoleCtrlHandler(null, true);
            if (!GenerateConsoleCtrlEvent(0, 0)) return Marshal.GetLastWin32Error();
            Thread.Sleep(150);
            return 0;
        } finally { FreeConsole(); }
    }

    public static int SendConfirmTerminateBatch(uint pid) {
        FreeConsole();
        if (!AttachConsole(pid)) return Marshal.GetLastWin32Error();
        try {
            IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
            if (hIn == IntPtr.Zero || hIn == new IntPtr(-1)) return -1;
            var rec = new INPUT_RECORD[4];
            rec[0].EventType = KEY_EVENT; rec[0].KeyEvent = new KEY_EVENT_RECORD { bKeyDown = true, wRepeatCount = 1, wVirtualKeyCode = 0x4E, UnicodeChar = 'N' };
            rec[1].EventType = KEY_EVENT; rec[1].KeyEvent = new KEY_EVENT_RECORD { bKeyDown = false, wRepeatCount = 1, wVirtualKeyCode = 0x4E, UnicodeChar = 'N' };
            rec[2].EventType = KEY_EVENT; rec[2].KeyEvent = new KEY_EVENT_RECORD { bKeyDown = true, wRepeatCount = 1, wVirtualKeyCode = 0x0D, UnicodeChar = '\r' };
            rec[3].EventType = KEY_EVENT; rec[3].KeyEvent = new KEY_EVENT_RECORD { bKeyDown = false, wRepeatCount = 1, wVirtualKeyCode = 0x0D, UnicodeChar = '\r' };
            uint w;
            WriteConsoleInputW(hIn, rec, 4, out w);
            Thread.Sleep(50);
            return 0;
        } finally { FreeConsole(); }
    }
}
'@
exit ([SigHelper]::$methodCall([uint32]$TargetPid))
"@
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($helperCode))
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'powershell.exe'
    $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $p = [System.Diagnostics.Process]::Start($psi)
    $null = $p.WaitForExit(10000)
    return $p.ExitCode
}

function Get-ListeningUdpPortsForPid {
    param([int]$ProcessId)
    $ports = New-Object 'System.Collections.Generic.HashSet[int]'
    try {
        $eps = Get-NetUDPEndpoint -OwningProcess $ProcessId -ErrorAction SilentlyContinue
        if ($null -ne $eps) {
            foreach ($ep in $eps) { $null = $ports.Add([int]$ep.LocalPort) }
        }
    } catch { }

    if ($ports.Count -eq 0) {
        $lines = netstat -ano -p udp 2>$null
        foreach ($line in $lines) {
            if ($line -match '^\s*UDP\s+\S+:(\d+)\s+\S+\s+(\d+)\s*$') {
                if ([int]$Matches[2] -eq $ProcessId) {
                    $null = $ports.Add([int]$Matches[1])
                }
            }
        }
    }
    return @($ports | Sort-Object)
}

# ==============================================================================
# Чтение конфигурации из server_config.json (и fallback на start_server.bat)
# ==============================================================================
$startBatPath = Join-Path $scriptRoot 'start_server.bat'
if (-not (Test-Path -LiteralPath $startBatPath)) {
    Write-Host "[FAIL] Не найден файл запуска: $startBatPath" -ForegroundColor Red
    exit 1
}

$existingProc = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue)
if ($existingProc.Count -gt 0) {
    $pids = ($existingProc | ForEach-Object { $_.Id }) -join ', '
    Write-Host "[FAIL] В системе уже запущен valheim_server.exe (PID: $pids). Остановите его перед запуском теста." -ForegroundColor Red
    exit 1
}

$batLines = Get-Content -LiteralPath $startBatPath -Encoding UTF8
$cfg = @{
    SERVER_DIR       = ''
    GALE_PROFILE_DIR = ''
    SERVER_NAME      = 'MyValheimServer'
    WORLD_NAME       = 'MyWorld'
    PORT             = '2456'
    PUBLIC           = '0'
    EXTRA_ARGS       = ''
}
$hasCrossplayInBat = $false
foreach ($ln in $batLines) {
    if ($ln -match '^\s*set\s+"([A-Z_]+)=(.*)"\s*$') {
        $k = $Matches[1]
        $v = $Matches[2]
        if ($cfg.ContainsKey($k)) { $cfg[$k] = $v }
    }
    if ($ln -notmatch '^\s*rem\b' -and $ln -match '(^|\s)-crossplay(\s|$)') {
        $hasCrossplayInBat = $true
    }
}

$jsonCfgPath = Join-Path $scriptRoot 'server_config.json'
if (Test-Path -LiteralPath $jsonCfgPath) {
    try {
        $jc = Get-Content -LiteralPath $jsonCfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($jc.PSObject.Properties['ServerDir'])      { $cfg['SERVER_DIR'] = [string]$jc.ServerDir }
        if ($jc.PSObject.Properties['GaleProfileDir']) { $cfg['GALE_PROFILE_DIR'] = [string]$jc.GaleProfileDir }
        if ($jc.PSObject.Properties['ServerName'] -and -not [string]::IsNullOrWhiteSpace([string]$jc.ServerName)) { $cfg['SERVER_NAME'] = [string]$jc.ServerName }
        if ($jc.PSObject.Properties['WorldName']  -and -not [string]::IsNullOrWhiteSpace([string]$jc.WorldName))  { $cfg['WORLD_NAME']  = [string]$jc.WorldName }
        if ($jc.PSObject.Properties['Port']       -and [int]$jc.Port -gt 0)                                        { $cfg['PORT']        = [string]$jc.Port }
        if ($jc.PSObject.Properties['Public'])         { $cfg['PUBLIC'] = [string]$jc.Public }
        if ($jc.PSObject.Properties['ExtraArgs'])      { $cfg['EXTRA_ARGS'] = [string]$jc.ExtraArgs }
    } catch { }
}

if ($cfg['EXTRA_ARGS'] -and $cfg['EXTRA_ARGS'] -match '(^|\s)-crossplay(\s|$)') {
    $hasCrossplayInBat = $true
}
if ($env:VALHEIM_EXTRA_ARGS -and $env:VALHEIM_EXTRA_ARGS -match '(^|\s)-crossplay(\s|$)') {
    $hasCrossplayInBat = $true
}

$serverName = $cfg['SERVER_NAME']
$worldName  = $cfg['WORLD_NAME']
$gamePort   = [int]$cfg['PORT']
$queryPort  = $gamePort + 1

$logsDir = Join-Path $scriptRoot 'logs'
if (-not (Test-Path -LiteralPath $logsDir)) {
    $null = New-Item -ItemType Directory -Path $logsDir -Force
}
$serverLogPath   = Join-Path $logsDir 'server_latest.log'
$launcherLogPath = Join-Path $logsDir 'test_launcher_output.log'
$localBepLogPath = Join-Path $scriptRoot 'server_bepinex\LogOutput.log'

foreach ($f in @($serverLogPath, $launcherLogPath)) {
    if (Test-Path -LiteralPath $f) {
        Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
    }
}

$galeRunning = @(Get-Process -Name 'gale' -ErrorAction SilentlyContinue)
$galeNote = if ($galeRunning.Count -gt 0) { "открыт (PID: $(($galeRunning | ForEach-Object { $_.Id }) -join ', '))" } else { 'закрыт' }

Write-Host '====================================================================' -ForegroundColor Cyan
Write-Host '  Сквозная самопроверка Valheim Dedicated Server (test_server.ps1)' -ForegroundColor Cyan
Write-Host '====================================================================' -ForegroundColor Cyan
Write-Host ("Скрипт запуска : {0}" -f $startBatPath)
Write-Host ("Сервер / Мир   : {0} / {1} (UDP {2}/{3})" -f $serverName, $worldName, $gamePort, $queryPort)
Write-Host ("Статус Gale    : {0}" -f $galeNote)
Write-Host ''

# Результаты этапов
$stageResults = [ordered]@{
    Stage1_Sync     = [PSCustomObject]@{ Name = 'Этап 1 (Sync + защита моста)';  Status = 'PENDING'; Details = '' }
    Stage2_BepInEx  = [PSCustomObject]@{ Name = 'Этап 2 (BepInEx & Doorstop)';   Status = 'PENDING'; Details = '' }
    Stage3_Server   = [PSCustomObject]@{ Name = 'Этап 3 (Игровой сервер)';       Status = 'PENDING'; Details = '' }
    Stage4_Network  = [PSCustomObject]@{ Name = 'Этап 4 (Сеть и A2S_INFO)';      Status = 'PENDING'; Details = '' }
    Stage4b_Bridge  = [PSCustomObject]@{ Name = 'Этап 5 (API ValheimPanelBridge)'; Status = 'PENDING'; Details = '' }
    Stage4c_Backup  = [PSCustomObject]@{ Name = 'Этап 6 (Бэкап мира Valheim 1.0)'; Status = 'PENDING'; Details = '' }
    Stage4d_Gui     = [PSCustomObject]@{ Name = 'Этап 7 (Smoke-тест WPF GUI)';                    Status = 'PENDING'; Details = '' }
    Stage4e_V21     = [PSCustomObject]@{ Name = 'Этап 8 (Модули v2.1: Guard, Rescue, Pin, Web)';   Status = 'PENDING'; Details = '' }
    Stage5_Shutdown = [PSCustomObject]@{ Name = 'Этап 9 (Остановка и сейв)';                        Status = 'PENDING'; Details = '' }
}

$loadedPluginsSummary = New-Object System.Collections.Generic.List[string]
$logWarningsAndErrors = New-Object System.Collections.Generic.List[string]
$cmdPid = 0
$valheimPid = 0
$prevNoRestart = $env:VALHEIM_NO_RESTART
$prevLogFile   = $env:VALHEIM_LOG_FILE
$prevValPublic = $env:VALHEIM_PUBLIC

# В Valheim 1.0.32 ZSteamMatchmaking.RegisterServer вызывает SteamGameServer.SetAdvertiseServerActive(true)
# только при -public 1; при -public 0 сокет 2457 открыт, но Steam SDK не отвечает на A2S_INFO.
$effectivePublic = $cfg['PUBLIC']
if ($cfg['PUBLIC'] -eq '0' -and -not $KeepPublicZero -and -not $hasCrossplayInBat) {
    $effectivePublic = '1'
    Write-Host '[INFO] В start_server.bat стоит PUBLIC=0 (при -public 0 Valheim не вызывает SetAdvertiseServerActive, и A2S_INFO молчит).' -ForegroundColor DarkCyan
    Write-Host '[INFO] Для живой проверки A2S_INFO на время теста передан VALHEIM_PUBLIC=1 (в обычном запуске остаётся PUBLIC=0).' -ForegroundColor DarkCyan
}

# Отметка времени начала теста (с допуском 1 с на гранулярность таймстемпов ФС)
$testStartTime = (Get-Date).AddSeconds(-1)

try {
    $env:VALHEIM_NO_RESTART = '1'
    $env:VALHEIM_LOG_FILE   = $serverLogPath
    if ($effectivePublic -ne $cfg['PUBLIC']) {
        $env:VALHEIM_PUBLIC = $effectivePublic
    }

    $overallSw = [System.Diagnostics.Stopwatch]::StartNew()
    $cmdPid = [ValheimTest.NativeConsole]::StartHiddenConsoleBatch($startBatPath, $scriptRoot, $launcherLogPath)
    Write-Host ("[INFO] Запущен start_server.bat (cmd.exe PID={0}, VALHEIM_NO_RESTART=1)" -f $cmdPid)

    # ==========================================================================
    # ЭТАП 1: Sync (ожидаем завершения sync_mods.ps1 и старта valheim_server.exe)
    # ==========================================================================
    $syncDone = $false
    $launcherText = ''
    $detectedServerDir = ''
    $expectedServerMods = New-Object System.Collections.Generic.List[string]
    $filteredClientMods = New-Object System.Collections.Generic.List[string]

    while ($overallSw.Elapsed.TotalSeconds -lt $StartupTimeoutSec) {
        $launcherText = Read-SharedText $launcherLogPath
        if ($launcherText -match '\[INFO\] Starting Valheim Dedicated Server') {
            $syncDone = $true
            break
        }
        $cmdAlive = $null -ne (Get-Process -Id $cmdPid -ErrorAction SilentlyContinue)
        if (-not $cmdAlive) {
            $launcherText = Read-SharedText $launcherLogPath
            break
        }
        Start-Sleep -Milliseconds 400
    }

    foreach ($ln in ($launcherText -split "`r?`n")) {
        if ($ln -match '^\[INFO\] Server directory\s*:\s*(.+)$') {
            $detectedServerDir = $Matches[1].Trim()
        } elseif ($ln -match '^\s*\+\s+([^\s\[]+)\s+\[') {
            $expectedServerMods.Add($Matches[1].Trim())
        } elseif ($ln -match '^\s*!\s+([^\s\[]+)\s+\[') {
            $expectedServerMods.Add($Matches[1].Trim())
        } elseif ($ln -match '^\s*-\s+([^\s\[]+)\s+\[') {
            $filteredClientMods.Add($Matches[1].Trim())
        }
    }

    $hasSyncErrors = ($launcherText -match '(?m)^\[ERROR\]')
    if (-not $syncDone -or $hasSyncErrors) {
        $stageResults.Stage1_Sync.Status = 'FAIL'
        $stageResults.Stage1_Sync.Details = 'sync_mods.ps1 или start_server.bat завершились с ошибкой до запуска сервера'
        Write-Host "[FAIL] Этап 1 (Sync): $($stageResults.Stage1_Sync.Details)" -ForegroundColor Red
        Write-Host '--- Вывод start_server.bat ---'
        Write-Host $launcherText
        throw 'Stage1 failed'
    }

    # Проверяем, что sync_mods.ps1 НЕ удалил встроенный серверный мост _ValheimPanelBridge
    $bridgeDllAfterSync = Join-Path $scriptRoot 'server_bepinex\plugins\_ValheimPanelBridge\ValheimPanelBridge.dll'
    if (-not (Test-Path -LiteralPath $bridgeDllAfterSync)) {
        $stageResults.Stage1_Sync.Status = 'FAIL'
        $stageResults.Stage1_Sync.Details = "После sync_mods.ps1 отсутствует _ValheimPanelBridge\ValheimPanelBridge.dll (не собран или удалён)"
        throw 'Stage1 failed: bridge dll missing'
    }

    # Дополняем список ожидаемых модов из структурированного отчёта last_sync_report.json (плюс защита моста)
    $syncReportPath = Join-Path $logsDir 'last_sync_report.json'
    $syncReportObj = $null
    $knownIssuesMap = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if (Test-Path -LiteralPath $syncReportPath) {
        try {
            $syncReportObj = Get-Content -LiteralPath $syncReportPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($syncReportObj -and $syncReportObj.PSObject.Properties['mods'] -and $null -ne $syncReportObj.mods) {
                $expectedServerMods.Clear()
                $filteredClientMods.Clear()
                foreach ($rm in @($syncReportObj.mods)) {
                    if ($rm.serverAction -eq 'Installed') {
                        $expectedServerMods.Add([string]$rm.packageId)
                        if (-not [string]::IsNullOrWhiteSpace([string]$rm.issueMessage)) {
                            $knownIssuesMap[[string]$rm.packageId] = [string]$rm.issueMessage
                        }
                    } elseif ($rm.serverAction -eq 'SkippedClient') {
                        $filteredClientMods.Add([string]$rm.packageId)
                    }
                }
            }
        } catch { }
    }

    $pluginsDir = Join-Path $scriptRoot 'server_bepinex\plugins'
    if (Test-Path -LiteralPath $pluginsDir) {
        Get-ChildItem -LiteralPath $pluginsDir -Directory | ForEach-Object {
            if (-not $expectedServerMods.Contains($_.Name)) {
                $expectedServerMods.Add($_.Name)
            }
        }
    }

    $issueCnt = if ($syncReportObj -and $syncReportObj.PSObject.Properties['issueCount']) { [int]$syncReportObj.issueCount } else { 0 }
    $stageResults.Stage1_Sync.Status = 'PASS'
    $stageResults.Stage1_Sync.Details = ("Код 0, _ValheimPanelBridge сохранён; серверных пакетов: {0}, отсечено клиентских: {1}, реальных предупреждений зависимостей: {2}" -f `
        $expectedServerMods.Count, $filteredClientMods.Count, $issueCnt)
    Write-Host ("[PASS] Этап 1 (Sync + защита моста): {0}" -f $stageResults.Stage1_Sync.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 2: BepInEx & Doorstop
    # ==========================================================================
    $steamBepLogPath = if (-not [string]::IsNullOrWhiteSpace($detectedServerDir)) {
        Join-Path $detectedServerDir 'BepInEx\LogOutput.log'
    } else { '' }

    $chainloaderComplete = $false
    $bepLogText = ''

    while ($overallSw.Elapsed.TotalSeconds -lt $StartupTimeoutSec) {
        if ($valheimPid -eq 0) {
            $vp = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue)
            if ($vp.Count -gt 0) { $valheimPid = $vp[0].Id }
        }

        if (Test-Path -LiteralPath $localBepLogPath) {
            $bepInfo = Get-Item -LiteralPath $localBepLogPath
            if ($bepInfo.LastWriteTime -ge $testStartTime) {
                $bepLogText = Read-SharedText $localBepLogPath
                if ($bepLogText -match 'Chainloader startup complete') {
                    $chainloaderComplete = $true
                    break
                }
            }
        }

        $cmdAlive = $null -ne (Get-Process -Id $cmdPid -ErrorAction SilentlyContinue)
        $srvAlive = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue).Count -gt 0
        if (-not $cmdAlive -and -not $srvAlive) {
            break
        }
        Start-Sleep -Milliseconds 500
    }

    if (-not (Test-Path -LiteralPath $localBepLogPath)) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "Локальный лог не создан: $localBepLogPath"
        throw 'Stage2 failed: missing local LogOutput.log'
    }

    $localBepItem = Get-Item -LiteralPath $localBepLogPath
    $steamLogTouched = $false
    if (-not [string]::IsNullOrWhiteSpace($steamBepLogPath) -and (Test-Path -LiteralPath $steamBepLogPath)) {
        $steamItem = Get-Item -LiteralPath $steamBepLogPath
        if ($steamItem.LastWriteTime -ge $testStartTime) {
            $steamLogTouched = $true
        }
    }

    $bepLogText = Read-SharedText $localBepLogPath
    $hasBepHeader = ($bepLogText -match '\[Message:\s*BepInEx\]\s*BepInEx\s+\S+\s*-\s*valheim_server')
    $hasChainloaderDone = ($bepLogText -match 'Chainloader startup complete')

    # Извлекаем все загруженные плагины (Loading [...]) и preloader-патчеры (Loaded N patcher method... from [...])
    foreach ($m in [regex]::Matches($bepLogText, '(?m)^\[Info\s*:\s*BepInEx\]\s*Loading\s*\[([^\]]+)\](.*)$')) {
        $loadedPluginsSummary.Add(($m.Groups[1].Value + $m.Groups[2].Value).Trim())
    }
    foreach ($m in [regex]::Matches($bepLogText, '(?m)^\[Info\s*:\s*BepInEx\]\s*Loaded\s+\d+\s+patcher\s+method[^\[]*\[([^\]]+)\]')) {
        $pName = $m.Groups[1].Value.Trim()
        if ($pName -notlike 'BepInEx.Preloader*') {
            $loadedPluginsSummary.Add("Patcher: $pName")
        }
    }

    # Функция проверки, содержит ли DLL настоящий плагин BepInEx (наследник BaseUnityPlugin или атрибут BepInPlugin)
    $cecilPath = Join-Path $scriptRoot 'server_bepinex\core\Mono.Cecil.dll'
    $cecilLoaded = $false
    if (Test-Path -LiteralPath $cecilPath) {
        try {
            if (-not ([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'Mono.Cecil' })) {
                Add-Type -Path $cecilPath
            }
            $cecilLoaded = $true
        } catch {
            $cecilLoaded = $false
        }
    }

    function Test-DllHasBepInPlugin {
        param([string]$DllPath)
        if (-not $cecilLoaded) { return $false }
        $modDef = $null
        try {
            $modDef = [Mono.Cecil.ModuleDefinition]::ReadModule($DllPath)
            foreach ($typeDef in $modDef.Types) {
                if ($typeDef.HasCustomAttributes) {
                    foreach ($ca in $typeDef.CustomAttributes) {
                        if ($ca.AttributeType.Name -eq 'BepInPlugin') { return $true }
                    }
                }
                $bt = $typeDef.BaseType
                if ($null -ne $bt -and ($bt.FullName -eq 'BepInEx.BaseUnityPlugin' -or $bt.Name -eq 'BaseUnityPlugin')) {
                    return $true
                }
            }
            return $false
        } catch {
            return $false
        } finally {
            if ($null -ne $modDef) { $modDef.Dispose() }
        }
    }

    $loadedTokens = @($loadedPluginsSummary | ForEach-Object { Normalize-ModToken $_ })
    $couldNotLoadLines = @([regex]::Matches($bepLogText, '(?m)^\[Error\s*:\s*BepInEx\]\s*Could not load\s*\[([^\]]+)\].*$') | ForEach-Object { $_.Value.Trim() })

    # Разделяем ожидаемые серверные пакеты на:
    #  1) Настоящие BepInEx-плагины / patchers -> проверяем "Loading [...]" в LogOutput.log
    #  2) Чистые библиотеки без BaseUnityPlugin (JsonDotNET, YamlDotNet и т.п.) -> проверяем физическое наличие DLL и отсутствие ошибок загрузки
    $patchersDir = Join-Path $scriptRoot 'server_bepinex\patchers'
    $missingServerMods = New-Object System.Collections.Generic.List[string]
    $libraryPackagesOk = New-Object System.Collections.Generic.List[string]
    $libraryErrors = New-Object System.Collections.Generic.List[string]
    $skippedDepWarnings = New-Object System.Collections.Generic.List[string]

    foreach ($modPkg in $expectedServerMods) {
        $shortName = if ($modPkg -match '^[^-]+-(.+)$') { $Matches[1] } else { $modPkg }
        $normMod = Normalize-ModToken $shortName

        $inPatchers = Test-Path -LiteralPath (Join-Path $patchersDir $modPkg) -PathType Container
        $pluginModDir = Join-Path $pluginsDir $modPkg
        $dllFiles = @()
        if (Test-Path -LiteralPath $pluginModDir -PathType Container) {
            $dllFiles = @(Get-ChildItem -LiteralPath $pluginModDir -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue)
        }
        $patcherDlls = @()
        if ($inPatchers) {
            $patcherDlls = @(Get-ChildItem -LiteralPath (Join-Path $patchersDir $modPkg) -Filter '*.dll' -Recurse -File -ErrorAction SilentlyContinue)
        }

        $isBepPlugin = $inPatchers
        if (-not $isBepPlugin -and $dllFiles.Count -gt 0) {
            foreach ($df in $dllFiles) {
                if (Test-DllHasBepInPlugin $df.FullName) {
                    $isBepPlugin = $true
                    break
                }
            }
        }

        if (-not $isBepPlugin -and -not $inPatchers) {
            # Чистая class-library без наследников BaseUnityPlugin
            if ($dllFiles.Count -eq 0) {
                $libraryErrors.Add("${modPkg}: отсутствуют DLL в server_bepinex\plugins")
            } else {
                $libFail = $false
                foreach ($df in $dllFiles) {
                    $escapedBase = [regex]::Escape($df.BaseName)
                    if ($bepLogText -match "(?i)(Could not load file or assembly[^\r\n]*$escapedBase|Could not load[^\r\n]*$escapedBase\.dll|FileNotFoundException[^\r\n]*$escapedBase)") {
                        $libraryErrors.Add("${modPkg} ($($df.Name)): ошибка загрузки в LogOutput.log")
                        $libFail = $true
                    }
                }
                if (-not $libFail) {
                    $libraryPackagesOk.Add("$modPkg ($(($dllFiles | ForEach-Object { $_.Name }) -join ', '))")
                }
            }
            continue
        }

        # Настоящий плагин BepInEx или patcher
        $matched = $false
        foreach ($lt in $loadedTokens) {
            if ($lt.Contains($normMod)) { $matched = $true; break }
        }
        if (-not $matched) {
            foreach ($dll in ($dllFiles + $patcherDlls)) {
                $dllTok = Normalize-ModToken $dll.BaseName
                foreach ($lt in $loadedTokens) {
                    if ($lt.Contains($dllTok)) { $matched = $true; break }
                }
                if ($matched) { break }
            }
        }

        if (-not $matched) {
            # Если сторонний мод (не _ValheimPanelBridge) уже имел известную проблему зависимостей в manifest.json
            # или явный "Could not load ... because it has missing dependencies:", фиксируем как предупреждение.
            $matchedCouldNotLoad = $couldNotLoadLines | Where-Object { (Normalize-ModToken $_).Contains($normMod) } | Select-Object -First 1
            if ($modPkg -ine '_ValheimPanelBridge' -and ($knownIssuesMap.ContainsKey($modPkg) -or $matchedCouldNotLoad)) {
                $why = if ($matchedCouldNotLoad) { $matchedCouldNotLoad } else { $knownIssuesMap[$modPkg] }
                $skippedDepWarnings.Add("${modPkg}: $why")
            } else {
                $missingServerMods.Add($modPkg)
            }
        }
    }

    # Проверяем, что ни один Client-side only мод не загрузился
    $leakedClientMods = New-Object System.Collections.Generic.List[string]
    foreach ($cMod in $filteredClientMods) {
        $shortName = if ($cMod -match '^[^-]+-(.+)$') { $Matches[1] } else { $cMod }
        $normClient = Normalize-ModToken $shortName
        foreach ($lt in $loadedTokens) {
            if ($lt.Contains($normClient)) {
                $leakedClientMods.Add($cMod)
                break
            }
        }
    }

    if ($localBepItem.LastWriteTime -lt $testStartTime) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "LogOutput.log не обновился (LastWriteTime=$($localBepItem.LastWriteTime))"
        throw 'Stage2 failed: stale LogOutput.log'
    }
    if ($steamLogTouched) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "Обновился LogOutput.log в папке Steam-сервера вместо изолированного .\server_bepinex"
        throw 'Stage2 failed: Steam BepInEx log touched'
    }
    if (-not $hasBepHeader -or -not $hasChainloaderDone) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "В LogOutput.log отсутствуют строки инициализации BepInEx/Chainloader (header=$hasBepHeader, chainloader=$hasChainloaderDone)"
        throw 'Stage2 failed: missing BepInEx markers'
    }
    if ($libraryErrors.Count -gt 0) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "Проблемы с библиотеками: $($libraryErrors -join '; ')"
        throw 'Stage2 failed: library verification failed'
    }
    if ($missingServerMods.Count -gt 0) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "Не загрузились ожидаемые серверные моды: $($missingServerMods -join ', ')"
        throw 'Stage2 failed: missing server mods'
    }
    if ($leakedClientMods.Count -gt 0) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details = "В логе обнаружены клиентские моды: $($leakedClientMods -join ', ')"
        throw 'Stage2 failed: leaked client mods'
    }

    $depWarnNote = if ($skippedDepWarnings.Count -gt 0) { "; пред. зависимостей сторонних модов: $($skippedDepWarnings.Count)" } else { '' }
    $stageResults.Stage2_BepInEx.Status = 'PASS'
    $stageResults.Stage2_BepInEx.Details = ("LogOutput.log обновлён ({0:HH:mm:ss}), плагинов: {1}, чистых библиотек проверено: {2} [{3}], клиентских: 0{4}" -f `
        $localBepItem.LastWriteTime, $loadedPluginsSummary.Count, $libraryPackagesOk.Count, ($libraryPackagesOk -join '; '), $depWarnNote)
    Write-Host ("[PASS] Этап 2 (BepInEx & Doorstop): {0}" -f $stageResults.Stage2_BepInEx.Details) -ForegroundColor Green
    foreach ($dw in $skippedDepWarnings) {
        Write-Host ("       [WARN] {0}" -f $dw) -ForegroundColor Yellow
    }

    # ==========================================================================
    # ЭТАП 3: Подъём игрового сервера (ожидаем Game server connected + готовность мира)
    # ==========================================================================
    Write-Host ("[INFO] Ожидание полного запуска мира '{0}' и строки 'Game server connected' (таймаут {1} с)..." -f $worldName, $StartupTimeoutSec)
    $serverConnected = $false
    $worldGenWaitNotified = $false

    while ($overallSw.Elapsed.TotalSeconds -lt $StartupTimeoutSec) {
        $vp = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue)
        if ($vp.Count -gt 0) {
            $valheimPid = $vp[0].Id
        } else {
            $cmdAlive = $null -ne (Get-Process -Id $cmdPid -ErrorAction SilentlyContinue)
            if (-not $cmdAlive) {
                $stageResults.Stage3_Server.Status = 'FAIL'
                $stageResults.Stage3_Server.Details = 'Процесс valheim_server.exe завершился до появления Game server connected'
                throw 'Stage3 failed: process exited prematurely'
            }
        }

        $srvTxt = Read-SharedText $serverLogPath
        $bepTxt = Read-SharedText $localBepLogPath
        $combined = $srvTxt + "`n" + $bepTxt

        if ($combined -match 'Game server connected') {
            $socketAndWorldReady = ($combined -match 'Loading:\s*Done\.\s*Total seconds sinze ZNet start:') -or ($combined -match 'Opened Steam server')
            if (-not $socketAndWorldReady) {
                if ($combined -match 'Generating locations' -and -not $worldGenWaitNotified) {
                    Write-Host "[INFO] Идёт первичная генерация локаций нового мира '$worldName' - ожидаю 'Opened Steam server'..."
                    $worldGenWaitNotified = $true
                }
            } else {
                $serverConnected = $true
                break
            }
        }
        Start-Sleep -Milliseconds 1000
    }

    # Повторно сканируем полный LogOutput.log после старта мира на предмет [Error] и [Fatal]
    $bepLogFull = Read-SharedText $localBepLogPath
    $hasFatalOrBepError = $false
    foreach ($ln in ($bepLogFull -split "`r?`n")) {
        if ($ln -match '^\[(Fatal|Error)\s*:\s*([^\]]+)\]\s*(.*)$') {
            $lvl = $Matches[1].Trim()
            $src = $Matches[2].Trim()
            $msg = $Matches[3].Trim()
            $entry = "[$lvl : $src] $msg"
            if (-not $logWarningsAndErrors.Contains($entry)) {
                $logWarningsAndErrors.Add($entry)
            }
            if (($lvl -ieq 'Fatal' -and $src -ieq 'BepInEx') -or
                $src -ieq 'ValheimPanelBridge' -or
                $msg -match 'Steam is not initialized|Awake of network backend failed|FileNotFoundException') {
                $hasFatalOrBepError = $true
            }
            if ($src -ieq 'BepInEx' -and $msg -match 'Could not load' -and $msg -notmatch 'because it has missing dependencies:') {
                $hasFatalOrBepError = $true
            }
        }
    }

    if ($logWarningsAndErrors.Count -gt 0) {
        foreach ($we in $logWarningsAndErrors) {
            if ($hasFatalOrBepError) {
                Write-Host ("[FAIL-LOG] Обнаружена критическая ошибка в LogOutput.log: {0}" -f $we) -ForegroundColor Red
            } else {
                Write-Host ("[WARN] Запись [Error] в LogOutput.log (неблокирующая): {0}" -f $we) -ForegroundColor Yellow
            }
        }
    }

    if ($hasFatalOrBepError) {
        $stageResults.Stage2_BepInEx.Status = 'FAIL'
        $stageResults.Stage2_BepInEx.Details += " | Найдены критические [Error]/[Fatal]: $($logWarningsAndErrors -join ' ; ')"
        throw 'Critical error found in LogOutput.log'
    }

    if (-not $serverConnected) {
        $stageResults.Stage3_Server.Status = 'FAIL'
        $stageResults.Stage3_Server.Details = "Таймаут ($StartupTimeoutSec с): строка 'Game server connected' не появилась"
        throw 'Stage3 failed: timeout waiting for Game server connected'
    }

    $connectedAtSec = [Math]::Round($overallSw.Elapsed.TotalSeconds, 1)
    $stageResults.Stage3_Server.Status = 'PASS'
    $stageResults.Stage3_Server.Details = ("Строка 'Game server connected' получена за {0} с (valheim_server.exe PID={1})" -f $connectedAtSec, $valheimPid)
    Write-Host ("[PASS] Этап 3 (Игровой сервер): {0}" -f $stageResults.Stage3_Server.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 4: Сеть (UDP-порты PORT и PORT+1 + живой запрос Steam A2S_INFO)
    # ==========================================================================
    $vpNow = Get-Process -Id $valheimPid -ErrorAction SilentlyContinue
    if ($null -eq $vpNow) {
        $stageResults.Stage4_Network.Status = 'FAIL'
        $stageResults.Stage4_Network.Details = "Процесс valheim_server.exe (PID=$valheimPid) не найден"
        throw 'Stage4 failed: process dead'
    }

    $udpPorts = @()
    for ($tryPort = 0; $tryPort -lt 15; $tryPort++) {
        $udpPorts = Get-ListeningUdpPortsForPid -ProcessId $valheimPid
        if (($udpPorts -contains $gamePort) -and (($udpPorts -contains $queryPort) -or $hasCrossplayInBat)) {
            break
        }
        Start-Sleep -Milliseconds 1000
    }

    $a2sResult = $null
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        $a2sResult = [ValheimTest.A2sClient]::Query('127.0.0.1', $queryPort, 3000)
        if ($a2sResult.Success) { break }
        Start-Sleep -Milliseconds 1500
    }

    # Повторно считываем UDP-порты после A2S-обмена
    $udpPorts = Get-ListeningUdpPortsForPid -ProcessId $valheimPid
    $hasGamePort  = ($udpPorts -contains $gamePort)
    $hasQueryPort = ($udpPorts -contains $queryPort)

    if (-not $hasGamePort -or (-not $hasQueryPort -and -not $hasCrossplayInBat)) {
        $a2sNote = if ($a2sResult -and $a2sResult.Success) {
            "A2S_INFO ответил Name='$($a2sResult.ServerName)', Map='$($a2sResult.MapName)'"
        } else {
            "A2S_INFO: $(if ($a2sResult) { $a2sResult.Error } else { 'n/a' })"
        }
        $stageResults.Stage4_Network.Status = 'FAIL'
        $stageResults.Stage4_Network.Details = ("Не открыты ожидаемые UDP-порты {0}/{1}. Открытые UDP-порты PID {2}: [{3}]; {4}" -f `
            $gamePort, $queryPort, $valheimPid, ($udpPorts -join ', '), $a2sNote)
        throw 'Stage4 failed: UDP ports missing'
    }

    if ($a2sResult.Success) {
        if ($a2sResult.ServerName -ne $serverName) {
            $stageResults.Stage4_Network.Status = 'FAIL'
            $stageResults.Stage4_Network.Details = ("A2S_INFO вернул имя '{0}', ожидалось '{1}'" -f $a2sResult.ServerName, $serverName)
            throw 'Stage4 failed: A2S server name mismatch'
        }
        $challengeLabel = if ($a2sResult.UsedChallenge) { 'с 0x41 challenge' } else { 'прямой ответ' }
        $stageResults.Stage4_Network.Status = 'PASS'
        $stageResults.Stage4_Network.Details = ("UDP [{0}] слушаются; A2S_INFO 127.0.0.1:{1} ({2}) -> Name='{3}', Map='{4}', Players={5}/{6}, AppID={7}, Ver='{8}'" -f `
            ($udpPorts -join ', '), $queryPort, $challengeLabel, $a2sResult.ServerName, $a2sResult.MapName, $a2sResult.Players, $a2sResult.MaxPlayers, $a2sResult.AppId, $a2sResult.Version)
        Write-Host ("[PASS] Этап 4 (Сеть и A2S_INFO): {0}" -f $stageResults.Stage4_Network.Details) -ForegroundColor Green
    } elseif ($hasCrossplayInBat) {
        $stageResults.Stage4_Network.Status = 'SKIP'
        $stageResults.Stage4_Network.Details = ("UDP [{0}] слушаются; A2S_INFO пропущен (включён -crossplay / PlayFab: {1})" -f ($udpPorts -join ', '), $a2sResult.Error)
        Write-Host ("[SKIP] Этап 4 (Сеть и A2S_INFO): {0}" -f $stageResults.Stage4_Network.Details) -ForegroundColor Yellow
    } elseif ($effectivePublic -eq '0') {
        $stageResults.Stage4_Network.Status = 'SKIP'
        $stageResults.Stage4_Network.Details = ("UDP [{0}] слушаются; A2S_INFO пропущен (при -public 0 Valheim не вызывает SetAdvertiseServerActive)" -f ($udpPorts -join ', '))
        Write-Host ("[SKIP] Этап 4 (Сеть и A2S_INFO): {0}" -f $stageResults.Stage4_Network.Details) -ForegroundColor Yellow
    } else {
        $stageResults.Stage4_Network.Status = 'FAIL'
        $stageResults.Stage4_Network.Details = ("UDP [{0}] открыты, но A2S_INFO на 127.0.0.1:{1} не ответил: {2}" -f ($udpPorts -join ', '), $queryPort, $a2sResult.Error)
        throw 'Stage4 failed: A2S_INFO failed'
    }

    # ==========================================================================
    # ЭТАП 5: Живая проверка API ValheimPanelBridge (GET /status, POST /save, POST /command info & players)
    # ==========================================================================
    $bridgeEndpointPath = Join-Path $scriptRoot '.cache\bridge_endpoint.json'
    if (-not (Test-Path -LiteralPath $bridgeEndpointPath)) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "Не найден файл эндпоинта моста: $bridgeEndpointPath"
        throw 'Stage4b failed: bridge_endpoint.json missing'
    }

    $ep = Get-Content -LiteralPath $bridgeEndpointPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $bridgeHeaders = @{ 'X-Bridge-Token' = [string]$ep.token }
    $bridgeBase = "http://$($ep.host):$($ep.port)"

    $stResp = Invoke-RestMethod -Uri "$bridgeBase/status" -Method Get -Headers $bridgeHeaders -TimeoutSec 10
    if (-not $stResp -or -not $stResp.ok -or $stResp.state -ne 'online') {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "GET /status вернул неожиданный статус: state=$($stResp.state), worldOpen=$($stResp.worldOpen)"
        throw 'Stage4b failed: bridge status not online'
    }
    if (-not ($stResp.PSObject.Properties['tickRate']) -or [double]$stResp.tickRate -le 0 -or -not ($stResp.PSObject.Properties['tickTimeMs'])) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "GET /status не содержит корректных полей tickRate/tickTimeMs"
        throw 'Stage4b failed: missing real tickRate telemetry'
    }
    if (-not ($stResp.PSObject.Properties['bridgeVersion']) -or [string]$stResp.bridgeVersion -ne '1.4.0') {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "Ожидалась версия моста 1.4.0, получено: $($stResp.bridgeVersion)"
        throw 'Stage4b failed: unexpected bridge version'
    }
    if ($stResp.prefabGuardTripped) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "Prefab Guard сработал на чистом запуске (пропало префабов: $($stResp.missingPrefabsCount))"
        throw 'Stage4b failed: prefab guard tripped unexpectedly'
    }

    $gcResp = Invoke-RestMethod -Uri "$bridgeBase/gc" -Method Post -Headers $bridgeHeaders -Body '{}' -ContentType 'application/json; charset=utf-8' -TimeoutSec 15
    if (-not $gcResp -or -not $gcResp.ok) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "POST /gc завершился ошибкой: $($gcResp.error)"
        throw 'Stage4b failed: bridge gc failed'
    }

    $saveResp = Invoke-RestMethod -Uri "$bridgeBase/save" -Method Post -Headers $bridgeHeaders -Body '{}' -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
    if (-not $saveResp -or -not $saveResp.ok) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "POST /save завершился ошибкой: $($saveResp.error)"
        throw 'Stage4b failed: bridge save failed'
    }

    $infoBody = (@{ command = 'info' } | ConvertTo-Json -Compress)
    $infoResp = Invoke-RestMethod -Uri "$bridgeBase/command" -Method Post -Headers $bridgeHeaders -Body ([System.Text.Encoding]::UTF8.GetBytes($infoBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 15
    if (-not $infoResp -or -not $infoResp.ok -or @($infoResp.output).Count -eq 0) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "POST /command (info) не вернул вывод"
        throw 'Stage4b failed: bridge info command failed'
    }

    $playersBody = (@{ command = 'players' } | ConvertTo-Json -Compress)
    $playersResp = Invoke-RestMethod -Uri "$bridgeBase/command" -Method Post -Headers $bridgeHeaders -Body ([System.Text.Encoding]::UTF8.GetBytes($playersBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 15
    if (-not $playersResp -or -not $playersResp.ok -or @($playersResp.output).Count -eq 0) {
        $stageResults.Stage4b_Bridge.Status = 'FAIL'
        $stageResults.Stage4b_Bridge.Details = "POST /command (players) не вернул вывод"
        throw 'Stage4b failed: bridge players command failed'
    }

    $stageResults.Stage4b_Bridge.Status = 'PASS'
    $stageResults.Stage4b_Bridge.Details = ("127.0.0.1:{0} | status=online (World='{1}', Day={2}, TickRate={3} т/с, {4} мс) | gc={5} мс | save={6} мс | info={7} стр. | players='{8}'" -f `
        $ep.port, $stResp.worldName, $stResp.day, $stResp.tickRate, $stResp.tickTimeMs, $gcResp.durationMs, $saveResp.durationMs, @($infoResp.output).Count, (@($playersResp.output)[0]))
    Write-Host ("[PASS] Этап 5 (API ValheimPanelBridge): {0}" -f $stageResults.Stage4b_Bridge.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 6: Живой бэкап мира Valheim 1.0 через backup_world.ps1
    # ==========================================================================
    $backupScript = Join-Path $scriptRoot 'backup_world.ps1'
    if (-not (Test-Path -LiteralPath $backupScript)) {
        $stageResults.Stage4c_Backup.Status = 'FAIL'
        $stageResults.Stage4c_Backup.Details = "Не найден скрипт бэкапа: $backupScript"
        throw 'Stage4c failed: backup_world.ps1 missing'
    }

    $bkJsonRaw = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $backupScript -Action Backup -WorldName $worldName -Tag manual -JsonOutput
    $bkExit = $LASTEXITCODE
    if ($bkExit -ne 0) {
        $stageResults.Stage4c_Backup.Status = 'FAIL'
        $stageResults.Stage4c_Backup.Details = "backup_world.ps1 завершился с кодом $bkExit : $bkJsonRaw"
        throw 'Stage4c failed: backup script error'
    }
    $bkObj = ($bkJsonRaw -join "`n") | ConvertFrom-Json
    if (-not $bkObj -or -not $bkObj.ok -or -not (Test-Path -LiteralPath $bkObj.fullPath)) {
        $stageResults.Stage4c_Backup.Status = 'FAIL'
        $stageResults.Stage4c_Backup.Details = "Не удалось подтвердить созданный архив бэкапа"
        throw 'Stage4c failed: archive missing'
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipCheck = [System.IO.Compression.ZipFile]::OpenRead($bkObj.fullPath)
    try {
        $entryNames = @($zipCheck.Entries | ForEach-Object { $_.FullName })
    } finally {
        $zipCheck.Dispose()
    }
    $hasV1OrLegacyInZip = ($entryNames | Where-Object { $_ -match '\.(fwl2|db2|fwl|db)$' }).Count -ge 2
    if (-not $hasV1OrLegacyInZip -or $bkObj.sizeBytes -le 0) {
        $stageResults.Stage4c_Backup.Status = 'FAIL'
        $stageResults.Stage4c_Backup.Details = "ZIP-архив $($bkObj.fileName) пуст или не содержит файлов мира ($($entryNames -join ', '))"
        throw 'Stage4c failed: invalid zip contents'
    }

    $stageResults.Stage4c_Backup.Status = 'PASS'
    $stageResults.Stage4c_Backup.Details = ("{0} ({1} файлов, {2} байт; live-save: {3})" -f $bkObj.fileName, $bkObj.fileCount, $bkObj.sizeBytes, $bkObj.liveSaveNote)
    Write-Host ("[PASS] Этап 6 (Бэкап мира Valheim 1.0): {0}" -f $stageResults.Stage4c_Backup.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 7: Smoke-тест нативного WPF-приложения ValheimServerPanel.exe --self-test
    # ==========================================================================
    $panelExe = Join-Path $scriptRoot 'ValheimServerPanel.exe'
    $selfTestLog = Join-Path $logsDir 'panel_selftest.log'
    if (Test-Path -LiteralPath $selfTestLog) { Remove-Item -LiteralPath $selfTestLog -Force -ErrorAction SilentlyContinue }

    if (-not (Test-Path -LiteralPath $panelExe)) {
        $stageResults.Stage4d_Gui.Status = 'FAIL'
        $stageResults.Stage4d_Gui.Details = "Не найден ValheimServerPanel.exe (запустите build_all.ps1)"
        throw 'Stage4d failed: panel exe missing'
    }

    $guiProc = Start-Process -FilePath $panelExe -ArgumentList '--self-test' -WorkingDirectory $scriptRoot -PassThru
    $guiDone = $guiProc.WaitForExit(60000)
    if (-not $guiDone) {
        try { $guiProc.Kill() } catch { }
        $stageResults.Stage4d_Gui.Status = 'FAIL'
        $stageResults.Stage4d_Gui.Details = 'ValheimServerPanel.exe --self-test не завершился за 60 с'
        throw 'Stage4d failed: gui timeout'
    }

    $stLogTxt = Read-SharedText $selfTestLog
    if ($guiProc.ExitCode -ne 0 -or $stLogTxt -notmatch 'RESULT\s*:\s*PASS') {
        $stageResults.Stage4d_Gui.Status = 'FAIL'
        $stageResults.Stage4d_Gui.Details = "Smoke-тест GUI провалился (exit=$($guiProc.ExitCode)); лог: $selfTestLog"
        throw 'Stage4d failed: gui selftest failed'
    }

    $releasePreviewsDir = Join-Path $logsDir 'release_previews'
    $expectedPreviews = @(
        '01_console_online.png',
        '02_inspector_collapsed.png',
        '03_players.png',
        '04_mods.png',
        '05_mod_cfg_pinned_ru.png',
        '06_automation_and_doctor.png',
        '07_settings_compact.png',
        '08_settings_world_rules.png',
        '09_ai_assistant.png',
        '10_help_and_mod_catalog.png',
        '11_share_friends_dialog.png',
        '12_onboarding_tour.png',
        '13_backups_pinned.png',
        '14_web_companion.png',
        '15_mod_diff_window.png',
        '16_players_rescue.png',
        '17_doctor_diagnostics.png',
        '18_discord_bot.png'
    )
    $missingPreviews = @()
    foreach ($pf in $expectedPreviews) {
        $pp = Join-Path $releasePreviewsDir $pf
        if (-not (Test-Path -LiteralPath $pp) -or (Get-Item -LiteralPath $pp).Length -le 1024) {
            $missingPreviews += $pf
        }
    }
    if ($missingPreviews.Count -gt 0) {
        $stageResults.Stage4d_Gui.Status = 'FAIL'
        $stageResults.Stage4d_Gui.Details = "Отсутствуют PNG-превью: $($missingPreviews -join ', ')"
        throw 'Stage4d failed: missing preview screenshots'
    }

    if ($stLogTxt -notmatch 'ProblemsCount\s*:\s*0\b') {
        $stageResults.Stage4d_Gui.Status = 'FAIL'
        $stageResults.Stage4d_Gui.Details = "На живом сервере обнаружены ошибки во вкладке Проблемы и ошибки (лог: $selfTestLog)"
        throw 'Stage4d failed: live problems count non-zero'
    }

    foreach ($reqCheck in @('ScheduleNoScrl', 'NotificationsNoScrl', 'DiskFormatCheck', 'DiscordCmdCheck', 'DiscordSlashCheck', 'DiscordPanelCheck', 'DiscordEphemeralCheck', 'DiscordChronicleCheck', 'DiscordTokGuard')) {
        if ($stLogTxt -notmatch "$reqCheck\s*:\s*PASS") {
            $stageResults.Stage4d_Gui.Status = 'FAIL'
            $stageResults.Stage4d_Gui.Details = "Проверка $reqCheck не прошла (лог: $selfTestLog)"
            throw "Stage4d failed: $reqCheck failed"
        }
    }

    $guiSummaryParts = @()
    foreach ($ln in ($stLogTxt -split "`r?`n")) {
        if ($ln -match '^(ZeroTier|Firewall|BridgeOnline|ProblemsCount|CuratedCatalog|BindingErrors|ScheduleNoScrl|NotificationsNoScrl|DiskFormatCheck|DiscordCmdCheck|DiscordSlashCheck|DiscordPanelCheck|DiscordEphemeralCheck|DiscordChronicleCheck|DiscordTokGuard)\s*:\s*(.+)$') {
            $guiSummaryParts += "$($Matches[1])=$($Matches[2].Trim())"
        }
    }
    $stageResults.Stage4d_Gui.Status = 'PASS'
    $stageResults.Stage4d_Gui.Details = ("Код 0, все 6 разделов + 18 PNG OK | " + ($guiSummaryParts -join ' | '))
    Write-Host ("[PASS] Этап 7 (Smoke-тест WPF GUI): {0}" -f $stageResults.Stage4d_Gui.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 8: Модули v2.1 (GET /prefab-audit, GET /rescue-cards, Pin/Unpin, Web)
    # ==========================================================================
    $prefabResp = Invoke-RestMethod -Uri "$bridgeBase/prefab-audit" -Method Get -Headers $bridgeHeaders -TimeoutSec 10
    if (-not $prefabResp -or -not $prefabResp.ok -or $prefabResp.guardTripped -or [int]$prefabResp.totalPrefabs -le 0) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "GET /prefab-audit ошибка: ok=$($prefabResp.ok), tripped=$($prefabResp.guardTripped), total=$($prefabResp.totalPrefabs)"
        throw 'Stage4e failed: prefab-audit check failed'
    }

    $rescueResp = Invoke-RestMethod -Uri "$bridgeBase/rescue-cards" -Method Get -Headers $bridgeHeaders -TimeoutSec 10
    if (-not $rescueResp -or -not $rescueResp.ok) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "GET /rescue-cards вернул ошибку: $($rescueResp.error)"
        throw 'Stage4e failed: rescue-cards check failed'
    }

    $chronResp = Invoke-RestMethod -Uri "$bridgeBase/chronicle/today" -Method Get -Headers $bridgeHeaders -TimeoutSec 15
    $chronReqProps = @('localDate', 'gameDayCurrent', 'worldCounts', 'deltas', 'players', 'raidsCount', 'totalDeaths', 'newBossesDefeated')
    $chronMissing = @($chronReqProps | Where-Object { -not $chronResp.PSObject.Properties[$_] })
    if (-not $chronResp -or -not $chronResp.ok -or $chronMissing.Count -gt 0) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "GET /chronicle/today невалидный ответ (не хватает полей: $($chronMissing -join ', '))"
        throw 'Stage4e failed: chronicle/today check failed'
    }

    $chronLivePath = Join-Path $logsDir 'chronicle_live.json'
    if (-not (Test-Path -LiteralPath $chronLivePath)) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "Не найден живой файл летописи: $chronLivePath"
        throw 'Stage4e failed: chronicle_live.json missing'
    }
    $chronLiveJson = Get-Content -LiteralPath $chronLivePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $chronLiveJson -or -not $chronLiveJson.PSObject.Properties['localDate']) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "Файл logs\chronicle_live.json содержит невалидный JSON"
        throw 'Stage4e failed: chronicle_live.json invalid'
    }

    $null = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $backupScript -Action Pin -WorldName $worldName -PinArchive $bkObj.fileName -Reason 'SelfTest'
    if ($LASTEXITCODE -ne 0) {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "backup_world.ps1 -PinArchive завершился с кодом $LASTEXITCODE"
        throw 'Stage4e failed: pin backup failed'
    }
    $listJsonRaw = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $backupScript -Action List -WorldName $worldName -JsonOutput
    $listItems = @(($listJsonRaw -join "`n") | ConvertFrom-Json)
    $pinnedMatch = $listItems | Where-Object { $_.fileName -eq $bkObj.fileName -and $_.isPinned -eq $true }
    if (-not $pinnedMatch) {
        $null = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $backupScript -Action Pin -WorldName $worldName -UnpinArchive $bkObj.fileName
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "Закреплённый архив $($bkObj.fileName) не отмечен isPinned=true в List -JsonOutput"
        throw 'Stage4e failed: pin verify failed'
    }
    $null = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $backupScript -Action Pin -WorldName $worldName -UnpinArchive $bkObj.fileName

    if ($stLogTxt -notmatch 'WebCompanionCheck\s*:\s*PASS') {
        $stageResults.Stage4e_V21.Status = 'FAIL'
        $stageResults.Stage4e_V21.Details = "В panel_selftest.log не найден WebCompanionCheck : PASS"
        throw 'Stage4e failed: web companion check failed'
    }

    $stageResults.Stage4e_V21.Status = 'PASS'
    $stageResults.Stage4e_V21.Details = ("prefab-audit={0} ({1} шт., {2}) | rescue-cards={3} | chronicle=PASS (day={4}, objs={5}) | Pin/Unpin=PASS | WebCompanion=PASS" -f `
        $prefabResp.guardStatus, $prefabResp.totalPrefabs, $worldName, $rescueResp.count, $chronResp.gameDayCurrent, $chronResp.worldCounts.totalObjects)
    Write-Host ("[PASS] Этап 8 (Модули v2.1/v2.3): {0}" -f $stageResults.Stage4e_V21.Details) -ForegroundColor Green

    # ==========================================================================
    # ЭТАП 9: Чистая остановка по Ctrl+C и проверка сейва мира
    # ==========================================================================
    Write-Host ("[INFO] Отправка штатного сигнала CTRL_C_EVENT процессу valheim_server.exe (PID={0})..." -f $valheimPid)
    $stopSw = [System.Diagnostics.Stopwatch]::StartNew()
    $sigRc = Invoke-ConsoleSignalHelper -Action 'CtrlC' -TargetPid $valheimPid
    if ($sigRc -ne 0) {
        Write-Host ("[WARN] Код возврата помощника Ctrl+C: {0} (пробую через консоль cmd.exe PID={1})" -f $sigRc, $cmdPid) -ForegroundColor Yellow
        $sigRc = Invoke-ConsoleSignalHelper -Action 'CtrlC' -TargetPid $cmdPid
    }

    $exitedCleanly = $false
    $valheimExitCode = $null
    $vpHandle = Get-Process -Id $valheimPid -ErrorAction SilentlyContinue
    if ($null -ne $vpHandle) {
        $exitedCleanly = $vpHandle.WaitForExit($ShutdownTimeoutSec * 1000)
        if ($exitedCleanly) {
            try { $valheimExitCode = $vpHandle.ExitCode } catch { $valheimExitCode = $null }
        }
    } else {
        $exitedCleanly = $true
    }
    $stopSw.Stop()

    if (-not $exitedCleanly) {
        Write-Host ("[FAIL] valheim_server.exe не завершился за {0} с - выполняю аварийный Stop-Process -Force!" -f $ShutdownTimeoutSec) -ForegroundColor Red
        Stop-Process -Id $valheimPid -Force -ErrorAction SilentlyContinue
        $stageResults.Stage5_Shutdown.Status = 'FAIL'
        $stageResults.Stage5_Shutdown.Details = "Процесс не завершился за $ShutdownTimeoutSec с по Ctrl+C (потребовался аварийный Force-kill)"
        throw 'Stage5 failed: shutdown timeout'
    }

    # Если cmd.exe после выхода valheim_server ждёт ответа на "Terminate batch job (Y/N)?", отправляем Y + Enter
    Start-Sleep -Milliseconds 300
    $cmdProc = Get-Process -Id $cmdPid -ErrorAction SilentlyContinue
    if ($null -ne $cmdProc -and -not $cmdProc.HasExited) {
        $null = Invoke-ConsoleSignalHelper -Action 'ConfirmY' -TargetPid $cmdPid
        $null = $cmdProc.WaitForExit(3000)
        if (-not $cmdProc.HasExited) {
            Stop-Process -Id $cmdPid -Force -ErrorAction SilentlyContinue
        }
    }

    # Проверяем признаки штатного завершения и сохранения мира в логах
    Start-Sleep -Milliseconds 500
    $finalSrvLog = Read-SharedText $serverLogPath
    $finalBepLog = Read-SharedText $localBepLogPath
    $combinedTail = $finalSrvLog + "`n" + $finalBepLog

    $shutdownMatches = New-Object System.Collections.Generic.List[string]
    foreach ($pat in @('World save \(5/5\) done.*', 'Game - OnApplicationQuit.*', 'ZNet Shutdown.*', 'ZNet OnDestroy.*', 'Net scene destroyed.*')) {
        $m = [regex]::Match($combinedTail, "(?m)^.*$pat\r?$")
        if ($m.Success) {
            $shutdownMatches.Add(($m.Value -replace '\r', '').Trim())
        }
    }

    # Проверяем файлы мира на диске (Valheim 1.0 формат worlds_local\<World>\_main.*.fwl2/.db2 И классический <World>.fwl/.db)
    $worldsLocal = Join-Path $env:USERPROFILE 'AppData\LocalLow\IronGate\Valheim\worlds_local'
    $worldFilesVerified = $false
    $worldSaveSummary = ''

    $v1WorldDir = Join-Path $worldsLocal $worldName
    $legacyFwl  = Join-Path $worldsLocal "$worldName.fwl"
    $legacyDb   = Join-Path $worldsLocal "$worldName.db"

    if (Test-Path -LiteralPath $v1WorldDir -PathType Container) {
        $fwl2 = @(Get-ChildItem -LiteralPath $v1WorldDir -Filter '*.fwl2' -File -Force | Sort-Object LastWriteTime -Descending)
        $db2  = @(Get-ChildItem -LiteralPath $v1WorldDir -Filter '*.db2'  -File -Force | Sort-Object LastWriteTime -Descending)
        if ($fwl2.Count -gt 0 -and $db2.Count -gt 0) {
            $latestFwl = $fwl2[0]
            $latestDb  = $db2[0]
            if ($latestFwl.LastWriteTime -ge $testStartTime -and $latestDb.LastWriteTime -ge $testStartTime -and $latestDb.Length -gt 0) {
                $worldFilesVerified = $true
                $worldSaveSummary = ("worlds_local\{0}\{1} ({2} B, {3:HH:mm:ss}) + {4} ({5} B, {6:HH:mm:ss})" -f `
                    $worldName, $latestFwl.Name, $latestFwl.Length, $latestFwl.LastWriteTime, `
                    $latestDb.Name, $latestDb.Length, $latestDb.LastWriteTime)
            }
        }
    }

    if (-not $worldFilesVerified -and (Test-Path -LiteralPath $legacyFwl) -and (Test-Path -LiteralPath $legacyDb)) {
        $fInfo = Get-Item -LiteralPath $legacyFwl
        $dInfo = Get-Item -LiteralPath $legacyDb
        if ($fInfo.LastWriteTime -ge $testStartTime -and $dInfo.LastWriteTime -ge $testStartTime -and $dInfo.Length -gt 0) {
            $worldFilesVerified = $true
            $worldSaveSummary = ("{0} ({1} B, {2:HH:mm:ss}) + {3} ({4} B, {5:HH:mm:ss})" -f `
                $fInfo.Name, $fInfo.Length, $fInfo.LastWriteTime, `
                $dInfo.Name, $dInfo.Length, $dInfo.LastWriteTime)
        }
    }

    # Финальная проверка отсутствия висящих процессов valheim_server.exe
    $leftover = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue)

    if (-not $worldFilesVerified) {
        $stageResults.Stage5_Shutdown.Status = 'FAIL'
        $stageResults.Stage5_Shutdown.Details = "Свежие файлы сохранения мира '$worldName' не найдены в $worldsLocal"
        throw 'Stage5 failed: missing fresh world files'
    }
    if ($shutdownMatches.Count -eq 0) {
        $stageResults.Stage5_Shutdown.Status = 'FAIL'
        $stageResults.Stage5_Shutdown.Details = 'В логе сервера отсутствуют маркеры штатного завершения (ZNet OnDestroy / Net scene destroyed / World saved)'
        throw 'Stage5 failed: missing clean shutdown log markers'
    }
    if ($leftover.Count -gt 0) {
        $stageResults.Stage5_Shutdown.Status = 'FAIL'
        $stageResults.Stage5_Shutdown.Details = "Остались висящие процессы valheim_server.exe (PID: $(($leftover | ForEach-Object { $_.Id }) -join ', '))"
        throw 'Stage5 failed: leftover valheim_server processes'
    }

    $exitCodeStr = if ($null -ne $valheimExitCode) { "$valheimExitCode" } else { '0' }
    $stageResults.Stage5_Shutdown.Status = 'PASS'
    $stageResults.Stage5_Shutdown.Details = ("Штатный выход за {0} с (exit={1}); сейв: {2}; висящих процессов: 0" -f `
        [Math]::Round($stopSw.Elapsed.TotalSeconds, 2), $exitCodeStr, $worldSaveSummary)
    Write-Host ("[PASS] Этап 9 (Остановка и сейв): {0}" -f $stageResults.Stage5_Shutdown.Details) -ForegroundColor Green
} catch {
    if ($_.Exception.Message -notlike 'Stage*failed*' -and $_.Exception.Message -notlike 'Critical error*') {
        Write-Host ("[ERROR] Исключение во время теста: {0}" -f $_.Exception.Message) -ForegroundColor Red
    }
} finally {
    $env:VALHEIM_NO_RESTART = $prevNoRestart
    $env:VALHEIM_LOG_FILE   = $prevLogFile
    $env:VALHEIM_PUBLIC     = $prevValPublic

    # Аварийная зачистка, если тест прервался на раннем этапе
    $lingerSrv = @(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue)
    foreach ($p in $lingerSrv) {
        try {
            $null = Invoke-ConsoleSignalHelper -Action 'CtrlC' -TargetPid $p.Id
            if (-not $p.WaitForExit(10000)) {
                Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            }
        } catch {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($cmdPid -gt 0) {
        $c = Get-Process -Id $cmdPid -ErrorAction SilentlyContinue
        if ($null -ne $c -and -not $c.HasExited) {
            $null = Invoke-ConsoleSignalHelper -Action 'ConfirmY' -TargetPid $cmdPid
            if (-not $c.WaitForExit(2000)) {
                Stop-Process -Id $cmdPid -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

# ==============================================================================
# Итоговая сводка самопроверки
# ==============================================================================
Write-Host ''
Write-Host '====================================================================' -ForegroundColor Cyan
Write-Host '  ИТОГОВЫЙ ОТЧЁТ САМОПРОВЕРКИ' -ForegroundColor Cyan
Write-Host '====================================================================' -ForegroundColor Cyan

$anyFail = $false
foreach ($st in $stageResults.Values) {
    $color = switch ($st.Status) {
        'PASS' { 'Green' }
        'SKIP' { 'Yellow' }
        default { $anyFail = $true; 'Red' }
    }
    Write-Host ("[{0}] {1}: {2}" -f $st.Status, $st.Name, $st.Details) -ForegroundColor $color
}

if ($logWarningsAndErrors.Count -gt 0) {
    Write-Host ''
    Write-Host 'Записи [Error]/[Fatal] из .\server_bepinex\LogOutput.log:' -ForegroundColor Yellow
    foreach ($we in $logWarningsAndErrors) {
        Write-Host ("  * {0}" -f $we) -ForegroundColor Yellow
    }
}

Write-Host '====================================================================' -ForegroundColor Cyan
if ($anyFail) {
    exit 1
}
exit 0
