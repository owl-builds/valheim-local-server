@echo off
chcp 65001 >nul
setlocal EnableExtensions

rem ============================================================================
rem  Default configuration (overridden by server_config.json if present)
rem ============================================================================
rem Leave SERVER_DIR empty for automatic detection via Steam registry / libraryfolders.vdf
set "SERVER_DIR="
rem Default Gale profile path (overridden by server_config.json):
set "GALE_PROFILE_DIR=%APPDATA%\com.kesomannen.gale\valheim\profiles\valheim\profiles\ValheimServer"
set "SERVER_NAME=MyValheimServer"
set "WORLD_NAME=MyWorld"
set "PORT=2456"
set "PASSWORD=change_me_password"
set "PUBLIC=0"
set "EXTRA_ARGS="
set "AUTO_RESTART=1"
set "BACKUP_ON_START=1"
set "BACKUP_ON_STOP=1"
set "CPU_THREAD_MODE=auto"
set "CPU_THREADS=0"
set "PROCESS_PRIORITY=AboveNormal"
set "SAVE_INTERVAL_MINUTES=30"
set "WORLD_PRESET="
set "MOD_COMBAT="
set "MOD_DEATHPENALTY="
set "MOD_RESOURCES="
set "MOD_RAIDS="
set "MOD_PORTALS="
rem ============================================================================
rem  Optional environment overrides (used by test_server.ps1 or custom runs):
rem    VALHEIM_NO_RESTART=1       -> single run, no auto-restart loop, no pause
rem    VALHEIM_LOG_FILE=path      -> custom path for Unity -logFile (default: .\logs\server_latest.log)
rem    VALHEIM_PUBLIC=0|1         -> override PUBLIC flag (e.g. 1 to enable Steam A2S_INFO queries in tests)
rem    VALHEIM_EXTRA_ARGS=...     -> extra flags appended to valheim_server.exe
rem    VALHEIM_SKIP_BAT_BACKUPS=1 -> skip prestart/poststop backup hooks in bat (used by GUI panel)
rem ============================================================================

set "SCRIPT_DIR=%~dp0"
set "CONFIG_FILE=%SCRIPT_DIR%server_config.json"
set "SYNC_SCRIPT=%SCRIPT_DIR%sync_mods.ps1"
set "BACKUP_SCRIPT=%SCRIPT_DIR%backup_world.ps1"
set "TARGET_BEPINEX=%SCRIPT_DIR%server_bepinex"
set "PRELOADER_DLL=%TARGET_BEPINEX%\core\BepInEx.Preloader.dll"

if exist "%CONFIG_FILE%" (
    for /f "usebackq tokens=1,* delims==" %%A in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "$c = Get-Content -LiteralPath '%CONFIG_FILE%' -Raw -Encoding UTF8 | ConvertFrom-Json; $map = @(@('SERVER_DIR','ServerDir'),@('GALE_PROFILE_DIR','GaleProfileDir'),@('SERVER_NAME','ServerName'),@('WORLD_NAME','WorldName'),@('PORT','Port'),@('PASSWORD','Password'),@('PUBLIC','Public'),@('EXTRA_ARGS','ExtraArgs'),@('AUTO_RESTART','AutoRestart'),@('BACKUP_ON_START','BackupOnStart'),@('BACKUP_ON_STOP','BackupOnStop'),@('CPU_THREAD_MODE','CpuThreadMode'),@('CPU_THREADS','CpuThreads'),@('PROCESS_PRIORITY','ProcessPriority'),@('SAVE_INTERVAL_MINUTES','SaveIntervalMinutes'),@('WORLD_PRESET','WorldPreset'),@('MOD_COMBAT','ModifierCombat'),@('MOD_DEATHPENALTY','ModifierDeathPenalty'),@('MOD_RESOURCES','ModifierResources'),@('MOD_RAIDS','ModifierRaids'),@('MOD_PORTALS','ModifierPortals')); foreach ($p in $map) { if ($c.PSObject.Properties.Name -contains $p[1]) { $v = $c.($p[1]); if ($null -ne $v) { if ($v -is [bool]) { $v = if ($v) { '1' } else { '0' } }; [Console]::WriteLine($p[0] + '=' + [string]$v) } } }"`) do (
        set "%%A=%%B"
    )
)

if defined VALHEIM_PUBLIC set "PUBLIC=%VALHEIM_PUBLIC%"

set "LAUNCH_FLAGS="
for /f "usebackq delims=" %%F in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "$parts = New-Object System.Collections.Generic.List[string]; $si = 0; if ([int]::TryParse('%SAVE_INTERVAL_MINUTES%', [ref]$si) -and $si -gt 0) { $parts.Add('-saveinterval ' + ($si * 60)) }; $pr = '%WORLD_PRESET%'.Trim(); if ($pr) { $parts.Add('-preset ' + $pr) }; $mods = @(@('combat','%MOD_COMBAT%'),@('deathpenalty','%MOD_DEATHPENALTY%'),@('resources','%MOD_RESOURCES%'),@('raids','%MOD_RAIDS%'),@('portals','%MOD_PORTALS%')); foreach ($m in $mods) { $mv = $m[1].Trim(); if ($mv) { $parts.Add('-modifier ' + $m[0] + ' ' + $mv) } }; $cm = '%CPU_THREAD_MODE%'.Trim().ToLowerInvariant(); $ct = 0; $null = [int]::TryParse('%CPU_THREADS%', [ref]$ct); $total = [Environment]::ProcessorCount; $target = 0; if ($cm -eq 'reserve2') { $target = [Math]::Max(2, $total - 2) } elseif ($cm -eq 'custom' -and $ct -ge 2) { $target = [Math]::Min($total, $ct) }; if ($target -ge 2 -and $target -lt $total) { $parts.Add('-job-worker-count ' + $target) }; [Console]::WriteLine($parts -join ' ')"`) do (
    set "LAUNCH_FLAGS=%%F"
)

set "EFFECTIVE_EXTRA_ARGS=%LAUNCH_FLAGS%"
if not "%EXTRA_ARGS%"=="" (
    if not "%EFFECTIVE_EXTRA_ARGS%"=="" (
        set "EFFECTIVE_EXTRA_ARGS=%EFFECTIVE_EXTRA_ARGS% %EXTRA_ARGS%"
    ) else (
        set "EFFECTIVE_EXTRA_ARGS=%EXTRA_ARGS%"
    )
)
if defined VALHEIM_EXTRA_ARGS (
    if not "%EFFECTIVE_EXTRA_ARGS%"=="" (
        set "EFFECTIVE_EXTRA_ARGS=%EFFECTIVE_EXTRA_ARGS% %VALHEIM_EXTRA_ARGS%"
    ) else (
        set "EFFECTIVE_EXTRA_ARGS=%VALHEIM_EXTRA_ARGS%"
    )
)

if defined VALHEIM_LOG_FILE (
    set "LOG_FILE=%VALHEIM_LOG_FILE%"
) else (
    set "LOG_FILE=%SCRIPT_DIR%logs\server_latest.log"
)

for %%F in ("%LOG_FILE%") do (
    set "LOG_FILE=%%~fF"
    if not exist "%%~dpF" mkdir "%%~dpF" >nul 2>&1
)

echo ============================================================
echo   Valheim Dedicated Server Launcher - Gale + BepInEx
echo ============================================================

rem --- 1. Resolve SERVER_DIR (auto-detect via Steam if empty) ---
if "%SERVER_DIR%"=="" (
    call :find_steam_server SERVER_DIR
)

if "%SERVER_DIR%"=="" (
    echo [ERROR] Could not automatically locate "Valheim dedicated server" in Steam libraries.
    echo [ERROR] Please install Valheim Dedicated Server via Steam or set SERVER_DIR manually at the top of start_server.bat.
    call :maybe_pause
    exit /b 1
)

if not exist "%SERVER_DIR%\valheim_server.exe" (
    echo [ERROR] valheim_server.exe was not found in SERVER_DIR:
    echo         "%SERVER_DIR%"
    echo [ERROR] Check the SERVER_DIR variable at the top of start_server.bat.
    call :maybe_pause
    exit /b 1
)

echo [INFO] Server directory : %SERVER_DIR%
echo [INFO] Gale profile     : %GALE_PROFILE_DIR%
echo [INFO] Local BepInEx    : %TARGET_BEPINEX%
echo [INFO] Server log file  : %LOG_FILE%
echo.

rem --- 2. Synchronize mods from Gale profile to .\server_bepinex ---
if not exist "%SYNC_SCRIPT%" (
    echo [ERROR] Mod sync script not found: "%SYNC_SCRIPT%"
    call :maybe_pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%SYNC_SCRIPT%" -ProfileDir "%GALE_PROFILE_DIR%" -TargetDir "%TARGET_BEPINEX%"
if errorlevel 1 (
    echo.
    echo [ERROR] Mod synchronization failed. Server startup aborted.
    call :maybe_pause
    exit /b 1
)

if not exist "%PRELOADER_DLL%" (
    echo [ERROR] BepInEx.Preloader.dll not found after sync: "%PRELOADER_DLL%"
    call :maybe_pause
    exit /b 1
)

rem --- 3. Ensure winhttp.dll and doorstop_config.ini exist in SERVER_DIR ---
if not exist "%SERVER_DIR%\winhttp.dll" (
    if exist "%GALE_PROFILE_DIR%\winhttp.dll" (
        echo [INFO] Copying winhttp.dll from Gale profile to server directory...
        copy /Y "%GALE_PROFILE_DIR%\winhttp.dll" "%SERVER_DIR%\winhttp.dll" >nul
        if errorlevel 1 (
            echo [ERROR] Failed to copy winhttp.dll to "%SERVER_DIR%".
            call :maybe_pause
            exit /b 1
        )
    ) else (
        echo [ERROR] winhttp.dll is missing in both SERVER_DIR and GALE_PROFILE_DIR.
        call :maybe_pause
        exit /b 1
    )
)

if not exist "%SERVER_DIR%\doorstop_config.ini" (
    if exist "%GALE_PROFILE_DIR%\doorstop_config.ini" (
        echo [INFO] Copying doorstop_config.ini from Gale profile to server directory...
        copy /Y "%GALE_PROFILE_DIR%\doorstop_config.ini" "%SERVER_DIR%\doorstop_config.ini" >nul
        if errorlevel 1 (
            echo [ERROR] Failed to copy doorstop_config.ini to "%SERVER_DIR%".
            call :maybe_pause
            exit /b 1
        )
    ) else (
        echo [ERROR] doorstop_config.ini is missing in both SERVER_DIR and GALE_PROFILE_DIR.
        call :maybe_pause
        exit /b 1
    )
)

if not exist "%SERVER_DIR%\.doorstop_version" (
    if exist "%GALE_PROFILE_DIR%\.doorstop_version" (
        copy /Y "%GALE_PROFILE_DIR%\.doorstop_version" "%SERVER_DIR%\.doorstop_version" >nul
    )
)

rem --- 4. Detect Unity Doorstop major version (v3 vs v4) ---
set "DOORSTOP_VER="
set "DOORSTOP_MAJOR="
if exist "%SERVER_DIR%\.doorstop_version" (
    set /p DOORSTOP_VER=<"%SERVER_DIR%\.doorstop_version"
) else if exist "%GALE_PROFILE_DIR%\.doorstop_version" (
    set /p DOORSTOP_VER=<"%GALE_PROFILE_DIR%\.doorstop_version"
)

if defined DOORSTOP_VER (
    for /f "tokens=1 delims=." %%V in ("%DOORSTOP_VER%") do set "DOORSTOP_MAJOR=%%V"
)

if not defined DOORSTOP_MAJOR (
    findstr /I /C:"target_assembly" "%SERVER_DIR%\doorstop_config.ini" >nul 2>&1
    if not errorlevel 1 (
        set "DOORSTOP_MAJOR=4"
    ) else (
        findstr /I /C:"targetAssembly" "%SERVER_DIR%\doorstop_config.ini" >nul 2>&1
        if not errorlevel 1 set "DOORSTOP_MAJOR=3"
    )
)

if "%DOORSTOP_MAJOR%"=="3" (
    set "DOORSTOP_FLAG_ENABLE=--doorstop-enable"
    set "DOORSTOP_FLAG_TARGET=--doorstop-target"
    echo [INFO] Detected Doorstop v3 [%DOORSTOP_VER%] - using --doorstop-target
) else (
    set "DOORSTOP_FLAG_ENABLE=--doorstop-enabled"
    set "DOORSTOP_FLAG_TARGET=--doorstop-target-assembly"
    echo [INFO] Detected Doorstop v4 [%DOORSTOP_VER%] - using --doorstop-target-assembly
)

rem --- 5. Optional pre-start backup (interactive bat runs only) ---
if "%BACKUP_ON_START%"=="1" (
    if not "%VALHEIM_NO_RESTART%"=="1" (
        if not "%VALHEIM_SKIP_BAT_BACKUPS%"=="1" (
            if exist "%BACKUP_SCRIPT%" (
                echo [INFO] Running pre-start world backup...
                powershell -NoProfile -ExecutionPolicy Bypass -File "%BACKUP_SCRIPT%" -Action Backup -WorldName "%WORLD_NAME%" -Tag prestart -SkipLiveSave
            )
        )
    )
)

rem --- 6. Launch valheim_server.exe (with crash auto-restart unless clean stop or VALHEIM_NO_RESTART=1) ---
set "SteamAppId=892970"

:run_loop
echo.
echo [INFO] Starting Valheim Dedicated Server...
echo [INFO] Name="%SERVER_NAME%" World="%WORLD_NAME%" Port=%PORT% Public=%PUBLIC%
echo [INFO] Press Ctrl+C ONCE in this window to save world and stop cleanly.
echo.

pushd "%SERVER_DIR%"
"%SERVER_DIR%\valheim_server.exe" -nographics -batchmode -console -name "%SERVER_NAME%" -port %PORT% -world "%WORLD_NAME%" -password "%PASSWORD%" -public %PUBLIC% -logFile "%LOG_FILE%" %EFFECTIVE_EXTRA_ARGS% %DOORSTOP_FLAG_ENABLE% true %DOORSTOP_FLAG_TARGET% "%PRELOADER_DLL%"
set "EXIT_CODE=%ERRORLEVEL%"
popd

echo.
if "%VALHEIM_NO_RESTART%"=="1" (
    echo [INFO] Single-run mode [VALHEIM_NO_RESTART=1]: valheim_server.exe exited with code %EXIT_CODE%.
    exit /b %EXIT_CODE%
)

rem Exit code 0 or -1073741510 / 3221225786 (0xC000013A = STATUS_CONTROL_C_EXIT) means clean / user-initiated stop
if "%EXIT_CODE%"=="0" (
    echo [INFO] valheim_server.exe stopped cleanly [exit code 0]. Auto-restart skipped.
    call :maybe_poststop_backup
    exit /b 0
)
if "%EXIT_CODE%"=="-1073741510" (
    echo [INFO] valheim_server.exe stopped via Ctrl+C [exit code %EXIT_CODE%]. Auto-restart skipped.
    call :maybe_poststop_backup
    exit /b 0
)
if "%EXIT_CODE%"=="3221225786" (
    echo [INFO] valheim_server.exe stopped via Ctrl+C [exit code %EXIT_CODE%]. Auto-restart skipped.
    call :maybe_poststop_backup
    exit /b 0
)

if "%AUTO_RESTART%"=="0" (
    echo [WARN] valheim_server.exe exited with code %EXIT_CODE%. Auto-restart is disabled in server_config.json.
    call :maybe_pause
    exit /b %EXIT_CODE%
)

echo [WARN] valheim_server.exe crashed with exit code %EXIT_CODE% at %TIME%.
echo [WARN] Restarting in 5 seconds... Press Ctrl+C to cancel.
timeout /t 5 /nobreak
goto :run_loop

:maybe_poststop_backup
if "%BACKUP_ON_STOP%"=="1" (
    if not "%VALHEIM_SKIP_BAT_BACKUPS%"=="1" (
        if exist "%BACKUP_SCRIPT%" (
            echo [INFO] Running post-stop world backup...
            powershell -NoProfile -ExecutionPolicy Bypass -File "%BACKUP_SCRIPT%" -Action Backup -WorldName "%WORLD_NAME%" -Tag poststop -SkipLiveSave
        )
    )
)
exit /b 0

:maybe_pause
if not "%VALHEIM_NO_RESTART%"=="1" pause
exit /b 0

rem ============================================================================
rem  Subroutine: Find "Valheim dedicated server" via Steam registry + libraryfolders.vdf
rem ============================================================================
:find_steam_server
setlocal EnableDelayedExpansion
set "FOUND_DIR="
set "STEAM_DIR="

for /f "tokens=2,*" %%A in ('reg query "HKCU\Software\Valve\Steam" /v SteamPath 2^>nul ^| findstr /I "SteamPath"') do (
    set "STEAM_DIR=%%B"
)
if not defined STEAM_DIR (
    for /f "tokens=2,*" %%A in ('reg query "HKLM\SOFTWARE\WOW6432Node\Valve\Steam" /v InstallPath 2^>nul ^| findstr /I "InstallPath"') do (
        set "STEAM_DIR=%%B"
    )
)
if not defined STEAM_DIR (
    for /f "tokens=2,*" %%A in ('reg query "HKLM\SOFTWARE\Valve\Steam" /v InstallPath 2^>nul ^| findstr /I "InstallPath"') do (
        set "STEAM_DIR=%%B"
    )
)

if defined STEAM_DIR (
    set "STEAM_DIR=!STEAM_DIR:/=\!"
    if "!STEAM_DIR:~-1!"=="\" set "STEAM_DIR=!STEAM_DIR:~0,-1!"

    if exist "!STEAM_DIR!\steamapps\common\Valheim dedicated server\valheim_server.exe" (
        set "FOUND_DIR=!STEAM_DIR!\steamapps\common\Valheim dedicated server"
    )

    if not defined FOUND_DIR (
        set "VDF_FILE=!STEAM_DIR!\steamapps\libraryfolders.vdf"
        if exist "!VDF_FILE!" (
            for /f "usebackq tokens=1,* delims=	 " %%K in (`findstr /R /C:"\"path\"" "!VDF_FILE!"`) do (
                if not defined FOUND_DIR (
                    set "LIB_PATH=%%~L"
                    set "LIB_PATH=!LIB_PATH:\\=\!"
                    if "!LIB_PATH:~-1!"=="\" set "LIB_PATH=!LIB_PATH:~0,-1!"
                    if exist "!LIB_PATH!\steamapps\common\Valheim dedicated server\valheim_server.exe" (
                        set "FOUND_DIR=!LIB_PATH!\steamapps\common\Valheim dedicated server"
                    )
                )
            )
        )
    )
)

endlocal & set "%~1=%FOUND_DIR%"
exit /b 0
