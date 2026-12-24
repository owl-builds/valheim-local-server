<#
.SYNOPSIS
    Единая сборка серверного моста ValheimPanelBridge.dll и десктопной панели ValheimServerPanel.exe.
.DESCRIPTION
    1. Находит папку Steam Valheim Dedicated Server (из server_config.json или реестра Steam / libraryfolders.vdf).
    2. Генерирует скандинавскую векторно-графическую иконку щита/руны src\ValheimServerPanel\Assets\app.ico.
    3. Компилирует ValheimPanelBridge.dll против реальных DLL Valheim 1.0 и BepInEx и кладёт в
       .\server_bepinex\plugins\_ValheimPanelBridge\ValheimPanelBridge.dll.
    4. Собирает однофайловый нативный ValheimServerPanel.exe (.NET 8 WPF) и выводит его в корень ValheimServerTools.
#>
[CmdletBinding()]
param(
    [string]$ServerDir = '',
    [switch]$RebuildIcon
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$root = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} else {
    Split-Path -Path $MyInvocation.MyCommand.Path -Parent
}

Write-Host '============================================================' -ForegroundColor Cyan
Write-Host '  Сборка ValheimPanelBridge.dll + ValheimServerPanel.exe' -ForegroundColor Cyan
Write-Host '============================================================' -ForegroundColor Cyan

# 1. Проверяем наличие dotnet SDK
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnetCmd) {
    Write-Host '[ERROR] Не найден dotnet SDK в PATH.' -ForegroundColor Red
    exit 1
}

# 2. Определяем папку Valheim Dedicated Server
if ([string]::IsNullOrWhiteSpace($ServerDir)) {
    $cfgPath = Join-Path $root 'server_config.json'
    if (Test-Path -LiteralPath $cfgPath) {
        try {
            $cfg = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($cfg -and $cfg.PSObject.Properties['ServerDir'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.ServerDir)) {
                $ServerDir = [string]$cfg.ServerDir
            }
        } catch { }
    }
}

if ([string]::IsNullOrWhiteSpace($ServerDir) -or -not (Test-Path -LiteralPath (Join-Path $ServerDir 'valheim_server.exe'))) {
    $steamPath = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steamPath) { $steamPath = (Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam' -ErrorAction SilentlyContinue).InstallPath }
    if (-not $steamPath) { $steamPath = (Get-ItemProperty 'HKLM:\SOFTWARE\Valve\Steam' -ErrorAction SilentlyContinue).InstallPath }

    $candidates = New-Object System.Collections.Generic.List[string]
    if ($steamPath) {
        $sp = $steamPath -replace '/', '\'
        $candidates.Add((Join-Path $sp 'steamapps\common\Valheim dedicated server'))
        $vdf = Join-Path $sp 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $vdf) {
            Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' | ForEach-Object {
                $lib = ($_.Matches[0].Groups[1].Value) -replace '\\\\', '\'
                $candidates.Add((Join-Path $lib 'steamapps\common\Valheim dedicated server'))
            }
        }
    }
    $ServerDir = $candidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'valheim_server.exe') } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($ServerDir) -or -not (Test-Path -LiteralPath (Join-Path $ServerDir 'valheim_server.exe'))) {
    Write-Host '[ERROR] Не найдена папка Valheim dedicated server. Передайте -ServerDir или проверьте Steam.' -ForegroundColor Red
    exit 1
}

$managedDir = Join-Path $ServerDir 'valheim_server_Data\Managed'
$bepCoreDir = Join-Path $root 'server_bepinex\core'

if (-not (Test-Path -LiteralPath (Join-Path $managedDir 'assembly_valheim.dll'))) {
    Write-Host "[ERROR] Не найдена assembly_valheim.dll в: $managedDir" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path -LiteralPath (Join-Path $bepCoreDir 'BepInEx.dll'))) {
    Write-Host "[ERROR] Не найдена BepInEx.dll в: $bepCoreDir (сначала выполните sync_mods.ps1)." -ForegroundColor Red
    exit 1
}

Write-Host "[INFO] Valheim Managed : $managedDir"
Write-Host "[INFO] BepInEx Core    : $bepCoreDir"

# 3. Генерация многоразмерной иконки щита/руны (16, 32, 48, 64, 256 px PNG-в-ICO)
$iconPath = Join-Path $root 'src\ValheimServerPanel\Assets\app.ico'
if ($RebuildIcon -or -not (Test-Path -LiteralPath $iconPath)) {
    Write-Host '[INFO] Генерация иконки щита/руны app.ico...' -ForegroundColor DarkCyan
    Add-Type -AssemblyName System.Drawing
    $iconDir = Split-Path -Path $iconPath -Parent
    if (-not (Test-Path -LiteralPath $iconDir)) { $null = New-Item -ItemType Directory -Path $iconDir -Force }

    $sizes = @(16, 32, 48, 64, 256)
    $pngBlobs = New-Object System.Collections.Generic.List[byte[]]

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.Clear([System.Drawing.Color]::Transparent)

            $s = [float]$sz
            # Скандинавский щит (полигон + мягкое закругление основания)
            $path = New-Object System.Drawing.Drawing2D.GraphicsPath
            $pTop    = New-Object System.Drawing.PointF(($s * 0.50), ($s * 0.06))
            $pTR     = New-Object System.Drawing.PointF(($s * 0.88), ($s * 0.20))
            $pMR     = New-Object System.Drawing.PointF(($s * 0.84), ($s * 0.56))
            $pBot    = New-Object System.Drawing.PointF(($s * 0.50), ($s * 0.94))
            $pML     = New-Object System.Drawing.PointF(($s * 0.16), ($s * 0.56))
            $pTL     = New-Object System.Drawing.PointF(($s * 0.12), ($s * 0.20))
            $path.AddLines([System.Drawing.PointF[]]@($pTop, $pTR, $pMR))
            $path.AddBezier($pMR, (New-Object System.Drawing.PointF(($s * 0.80), ($s * 0.78))), (New-Object System.Drawing.PointF(($s * 0.65), ($s * 0.88))), $pBot)
            $path.AddBezier($pBot, (New-Object System.Drawing.PointF(($s * 0.35), ($s * 0.88))), (New-Object System.Drawing.PointF(($s * 0.20), ($s * 0.78))), $pML)
            $path.AddLines([System.Drawing.PointF[]]@($pML, $pTL, $pTop))
            $path.CloseFigure()

            $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                (New-Object System.Drawing.PointF(0, 0)),
                (New-Object System.Drawing.PointF($s, $s)),
                [System.Drawing.Color]::FromArgb(255, 24, 34, 46),
                [System.Drawing.Color]::FromArgb(255, 11, 16, 22)
            )
            $g.FillPath($bgBrush, $path)
            $bgBrush.Dispose()

            $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 217, 155, 67), [Math]::Max(1.4, $s * 0.065))
            $borderPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.DrawPath($borderPen, $path)
            $borderPen.Dispose()
            $path.Dispose()

            # Руна внутри щита (золотая с тёплым свечением)
            $runePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 245, 204, 122), [Math]::Max(1.4, $s * 0.075))
            $runePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $runePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $runePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

            # Вертикальный ствол
            $g.DrawLine($runePen, ($s * 0.50), ($s * 0.24), ($s * 0.50), ($s * 0.77))
            # Верхние ветви (V-руна)
            $g.DrawLine($runePen, ($s * 0.31), ($s * 0.36), ($s * 0.50), ($s * 0.53))
            $g.DrawLine($runePen, ($s * 0.69), ($s * 0.36), ($s * 0.50), ($s * 0.53))
            # Нижние ветви
            $g.DrawLine($runePen, ($s * 0.35), ($s * 0.65), ($s * 0.50), ($s * 0.53))
            $g.DrawLine($runePen, ($s * 0.65), ($s * 0.65), ($s * 0.50), ($s * 0.53))
            $runePen.Dispose()

            $ms = New-Object System.IO.MemoryStream
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $pngBlobs.Add($ms.ToArray())
            $ms.Dispose()
        } finally {
            $g.Dispose()
            $bmp.Dispose()
        }
    }

    # Записываем ICO-контейнер с PNG-фреймами
    $fs = New-Object System.IO.FileStream($iconPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([uint16]0) # Reserved
        $bw.Write([uint16]1) # Type = ICO
        $bw.Write([uint16]$sizes.Count)

        $offset = 6 + ($sizes.Count * 16)
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $w = if ($sizes[$i] -ge 256) { [byte]0 } else { [byte]$sizes[$i] }
            $bw.Write($w)
            $bw.Write($w)
            $bw.Write([byte]0) # ColorCount
            $bw.Write([byte]0) # Reserved
            $bw.Write([uint16]1) # Planes
            $bw.Write([uint16]32) # BitCount
            $bw.Write([uint32]$pngBlobs[$i].Length)
            $bw.Write([uint32]$offset)
            $offset += $pngBlobs[$i].Length
        }
        foreach ($blob in $pngBlobs) {
            $bw.Write($blob)
        }
    } finally {
        $bw.Dispose()
        $fs.Dispose()
    }
    Write-Host "[OK]   Иконка создана: $iconPath" -ForegroundColor Green
}

# 4. Сборка серверного плагина-моста ValheimPanelBridge.dll
Write-Host ''
Write-Host '[1/4] Сборка ValheimPanelBridge.dll...' -ForegroundColor Cyan
$bridgeProj = Join-Path $root 'src\ValheimPanelBridge\ValheimPanelBridge.csproj'
& dotnet build $bridgeProj -c Release -v minimal "-p:ValheimManagedDir=$managedDir" "-p:BepInExCoreDir=$bepCoreDir"
if ($LASTEXITCODE -ne 0) {
    Write-Host '[ERROR] Ошибка сборки ValheimPanelBridge.dll' -ForegroundColor Red
    exit 1
}

$builtBridgeDll = Join-Path $root 'src\ValheimPanelBridge\bin\Release\ValheimPanelBridge.dll'
$bridgeTargetDir = Join-Path $root 'server_bepinex\plugins\_ValheimPanelBridge'
if (-not (Test-Path -LiteralPath $bridgeTargetDir)) {
    $null = New-Item -ItemType Directory -Path $bridgeTargetDir -Force
}
$bridgeTargetDll = Join-Path $bridgeTargetDir 'ValheimPanelBridge.dll'
Copy-Item -LiteralPath $builtBridgeDll -Destination $bridgeTargetDll -Force
$bInfo = Get-Item -LiteralPath $bridgeTargetDll
Write-Host ("[OK]   Установлен мост: {0} ({1:N0} байт)" -f $bridgeTargetDll, $bInfo.Length) -ForegroundColor Green

# 4.1 Сборка клиентского прелоадера ValheimLocalPrefsPatcher.dll
Write-Host ''
Write-Host '[2/4] Сборка ValheimLocalPrefsPatcher.dll...' -ForegroundColor Cyan
$localPrefsProj = Join-Path $root 'src\ValheimLocalPrefsPatcher\ValheimLocalPrefsPatcher.csproj'
if (Test-Path -LiteralPath $localPrefsProj) {
    & dotnet build $localPrefsProj -c Release -v minimal "-p:ValheimManagedDir=$managedDir" "-p:BepInExCoreDir=$bepCoreDir"
    if ($LASTEXITCODE -ne 0) {
        Write-Host '[ERROR] Ошибка сборки ValheimLocalPrefsPatcher.dll' -ForegroundColor Red
        exit 1
    }
    $builtPatcherDll = Join-Path $root 'src\ValheimLocalPrefsPatcher\bin\Release\ValheimLocalPrefsPatcher.dll'
    $pInfo = Get-Item -LiteralPath $builtPatcherDll
    Write-Host ("[OK]   Собран прелоадер: {0} ({1:N0} байт)" -f $builtPatcherDll, $pInfo.Length) -ForegroundColor Green
}

# 4.2 Сборка плагина ValheimRuCloudBridge.dll (включает встроенный ValheimLocalPrefsPatcher.dll)
Write-Host ''
Write-Host '[3/4] Сборка ValheimRuCloudBridge.dll...' -ForegroundColor Cyan
$ruCloudProj = Join-Path $root 'src\ValheimRuCloudBridge\ValheimRuCloudBridge.csproj'
if (Test-Path -LiteralPath $ruCloudProj) {
    & dotnet build $ruCloudProj -c Release -v minimal "-p:ValheimManagedDir=$managedDir" "-p:BepInExCoreDir=$bepCoreDir"
    if ($LASTEXITCODE -ne 0) {
        Write-Host '[ERROR] Ошибка сборки ValheimRuCloudBridge.dll' -ForegroundColor Red
        exit 1
    }
    $builtRuCloudDll = Join-Path $root 'src\ValheimRuCloudBridge\bin\Release\ValheimRuCloudBridge.dll'
    $rInfo = Get-Item -LiteralPath $builtRuCloudDll
    Write-Host ("[OK]   Собран RuCloudBridge: {0} ({1:N0} байт)" -f $builtRuCloudDll, $rInfo.Length) -ForegroundColor Green
}

# 5. Сборка и публикация ValheimServerPanel.exe (WPF .NET 8, один .exe в корне)
Write-Host ''
Write-Host '[4/4] Сборка ValheimServerPanel.exe...' -ForegroundColor Cyan
$panelProj = Join-Path $root 'src\ValheimServerPanel\ValheimServerPanel.csproj'
$publishTemp = Join-Path $root 'src\ValheimServerPanel\bin\PublishSingle'
if (Test-Path -LiteralPath $publishTemp) {
    Remove-Item -LiteralPath $publishTemp -Recurse -Force -ErrorAction SilentlyContinue
}

& dotnet publish $panelProj -c Release -r win-x64 --self-contained false -o $publishTemp -v minimal `
    -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) {
    Write-Host '[ERROR] Ошибка сборки ValheimServerPanel.exe' -ForegroundColor Red
    exit 1
}

$builtExe = Join-Path $publishTemp 'ValheimServerPanel.exe'
if (-not (Test-Path -LiteralPath $builtExe)) {
    Write-Host "[ERROR] Не найден собранный файл: $builtExe" -ForegroundColor Red
    exit 1
}

$targetExe = Join-Path $root 'ValheimServerPanel.exe'
Copy-Item -LiteralPath $builtExe -Destination $targetExe -Force
$eInfo = Get-Item -LiteralPath $targetExe
Write-Host ("[OK]   Собран GUI: {0} ({1:N2} МБ)" -f $targetExe, ($eInfo.Length / 1MB)) -ForegroundColor Green

$requiredAssets = @(
    @{ Rel = 'config_catalog_ru.json';            Label = 'Каталог переводов модов' },
    @{ Rel = 'help_knowledge_ru.json';            Label = 'База знаний справки' },
    @{ Rel = 'automation_config.json';            Label = 'Конфиг автоматизации' },
    @{ Rel = 'data\curated_mods_catalog_ru.json'; Label = 'Каталог проверенных модов' },
    @{ Rel = 'web_companion_ui\index.html';       Label = 'UI веб-пульта (index.html)' },
    @{ Rel = 'web_companion_ui\styles.css';       Label = 'UI веб-пульта (styles.css)' },
    @{ Rel = 'web_companion_ui\app.js';           Label = 'UI веб-пульта (app.js)' }
)
foreach ($asset in $requiredAssets) {
    $assetPath = Join-Path $root $asset.Rel
    if (Test-Path -LiteralPath $assetPath) {
        $aInfo = Get-Item -LiteralPath $assetPath
        Write-Host ("[OK]   {0}: {1} ({2:N1} КБ)" -f $asset.Label, $assetPath, ($aInfo.Length / 1KB)) -ForegroundColor Green
    } else {
        Write-Host ("[WARN] Не найден {0} ({1})" -f $asset.Rel, $asset.Label) -ForegroundColor Yellow
    }
}

Write-Host ''
Write-Host '============================================================' -ForegroundColor Cyan
Write-Host '  Сборка полностью завершена без ошибок!' -ForegroundColor Green
Write-Host '============================================================' -ForegroundColor Cyan
exit 0
