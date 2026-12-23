<#
.SYNOPSIS
    Система резервного копирования и безопасного восстановления миров Valheim 1.0 (чанк-формат + легаси).
.DESCRIPTION
    Поддерживает:
      - Backup  : при запущенном сервере дергает POST /save в ValheimPanelBridge, затем упаковывает
                  папку мира worlds_local\<WorldName>\ (.chunk, .fwl2, .db2, .chunks, .ok) и легаси <WorldName>.fwl/.db
                  с FileShare.ReadWrite в .\backups\<WorldName>_YYYY-MM-DD_HH-mm-ss_<tag>.zip с ротацией.
      - Restore : разрешено строго при остановленном valheim_server.exe; автоматически создаёт страховочный
                  бэкап текущего мира с тегом prerestore, проверяет валидность ZIP и распаковывает мир.
      - List    : выводит список архивов из .\backups\.
#>
[CmdletBinding()]
param(
    [ValidateSet('Backup', 'Restore', 'List', 'Prune', 'Pin')]
    [string]$Action = 'Backup',

    [string]$WorldName = '',

    [ValidateSet('manual', 'prestart', 'poststop', 'auto', 'prerestore')]
    [string]$Tag = 'manual',

    [string]$BackupFile = '',

    [int]$MaxKeep = 0,

    [switch]$SkipLiveSave,

    [string]$WorldsDir = '',

    [string]$BackupsDir = '',

    [int]$PinLatest = 0,

    [string]$Reason = '',

    [string]$PinArchive = '',

    [string]$UnpinArchive = '',

    [switch]$JsonOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$scriptRoot = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
} else {
    Split-Path -Path $MyInvocation.MyCommand.Path -Parent
}

# Чтение настроек из server_config.json
$configPath = Join-Path $scriptRoot 'server_config.json'
$cfg = $null
if (Test-Path -LiteralPath $configPath) {
    try {
        $cfg = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        $cfg = $null
    }
}

if ([string]::IsNullOrWhiteSpace($WorldName)) {
    $WorldName = if ($cfg -and $cfg.PSObject.Properties['WorldName'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.WorldName)) {
        [string]$cfg.WorldName
    } else {
        'MyWorld'
    }
}

if ($MaxKeep -le 0) {
    $MaxKeep = if ($cfg -and $cfg.PSObject.Properties['BackupMaxKeep'] -and [int]$cfg.BackupMaxKeep -gt 0) {
        [int]$cfg.BackupMaxKeep
    } else {
        15
    }
}

if ([string]::IsNullOrWhiteSpace($WorldsDir)) {
    $WorldsDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\IronGate\Valheim\worlds_local'
}

if ([string]::IsNullOrWhiteSpace($BackupsDir)) {
    $BackupsDir = Join-Path $scriptRoot 'backups'
}

if (-not (Test-Path -LiteralPath $BackupsDir)) {
    $null = New-Item -ItemType Directory -Path $BackupsDir -Force
}

function Write-Info {
    param([string]$Msg, [ConsoleColor]$Color = [ConsoleColor]::Gray)
    if (-not $JsonOutput) {
        Write-Host $Msg -ForegroundColor $Color
    }
}

function Test-ValheimServerRunning {
    return (@(Get-Process -Name 'valheim_server' -ErrorAction SilentlyContinue).Count -gt 0)
}

function Invoke-BridgeLiveSave {
    $endpointPath = Join-Path $scriptRoot '.cache\bridge_endpoint.json'
    if (-not (Test-Path -LiteralPath $endpointPath)) {
        return [PSCustomObject]@{ Attempted = $false; Success = $false; Message = 'Файл bridge_endpoint.json не найден' }
    }

    try {
        $ep = Get-Content -LiteralPath $endpointPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $procId = [int]$ep.pid
        if ($null -eq (Get-Process -Id $procId -ErrorAction SilentlyContinue)) {
            return [PSCustomObject]@{ Attempted = $false; Success = $false; Message = 'Процесс моста не активен' }
        }

        $uri = "http://$($ep.host):$($ep.port)/save"
        $headers = @{ 'X-Bridge-Token' = [string]$ep.token }
        $resp = Invoke-RestMethod -Uri $uri -Method Post -Headers $headers -Body '{}' -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
        if ($resp -and $resp.ok) {
            return [PSCustomObject]@{
                Attempted  = $true
                Success    = $true
                DurationMs = $resp.durationMs
                Message    = [string]$resp.message
            }
        }
        $err = if ($resp -and $resp.error) { [string]$resp.error } else { 'Неизвестный ответ моста' }
        return [PSCustomObject]@{ Attempted = $true; Success = $false; Message = $err }
    } catch {
        return [PSCustomObject]@{ Attempted = $true; Success = $false; Message = $_.Exception.Message }
    }
}

function Get-WorldSourceFiles {
    param([string]$TargetWorldName)

    $items = New-Object System.Collections.Generic.List[object]
    $hasV1Folder = $false
    $hasLegacy = $false

    $v1Dir = Join-Path $WorldsDir $TargetWorldName
    if (Test-Path -LiteralPath $v1Dir -PathType Container) {
        $normDir = $v1Dir.TrimEnd('\', '/')
        $files = @(Get-ChildItem -LiteralPath $v1Dir -Recurse -File -Force)
        foreach ($f in $files) {
            $relInside = $f.FullName.Substring($normDir.Length + 1).Replace('\', '/')
            $entryName = "$TargetWorldName/$relInside"
            $items.Add([PSCustomObject]@{
                FullPath  = $f.FullName
                EntryName = $entryName
                Length    = $f.Length
            })
        }
        if ($files.Count -gt 0) { $hasV1Folder = $true }
    }

    foreach ($ext in @('.fwl', '.db')) {
        $legacyFile = Join-Path $WorldsDir ($TargetWorldName + $ext)
        if (Test-Path -LiteralPath $legacyFile -PathType Leaf) {
            $fi = Get-Item -LiteralPath $legacyFile
            $items.Add([PSCustomObject]@{
                FullPath  = $fi.FullName
                EntryName = $fi.Name
                Length    = $fi.Length
            })
            $hasLegacy = $true
        }
    }

    return [PSCustomObject]@{
        Files       = $items
        HasV1Folder = $hasV1Folder
        HasLegacy   = $hasLegacy
    }
}

function Get-PinnedBackupsPath {
    return (Join-Path $BackupsDir 'pinned_backups.json')
}

function Read-PinnedBackups {
    $path = Get-PinnedBackupsPath
    $list = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        return @()
    }

    try {
        $raw = Get-Content -LiteralPath $path -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
        $parsed = $raw | ConvertFrom-Json
        if ($null -eq $parsed) { return @() }

        $items = @($parsed)
        foreach ($it in $items) {
            if ($null -eq $it) { continue }
            if ($it -is [string]) {
                $fn = $it.Trim()
                if (-not [string]::IsNullOrEmpty($fn)) {
                    $list.Add([PSCustomObject]@{
                        fileName  = [System.IO.Path]::GetFileName($fn)
                        reason    = 'manual'
                        pinnedUtc = ''
                    })
                }
            } elseif ($it.PSObject.Properties['fileName'] -and -not [string]::IsNullOrWhiteSpace([string]$it.fileName)) {
                $r = if ($it.PSObject.Properties['reason'] -and $null -ne $it.reason) { [string]$it.reason } else { '' }
                $pUtc = if ($it.PSObject.Properties['pinnedUtc'] -and $null -ne $it.pinnedUtc) { [string]$it.pinnedUtc } else { '' }
                $list.Add([PSCustomObject]@{
                    fileName  = [System.IO.Path]::GetFileName([string]$it.fileName)
                    reason    = $r
                    pinnedUtc = $pUtc
                })
            }
        }
    } catch {
        Write-Info ("[WARN] Не удалось прочитать pinned_backups.json: {0}" -f $_.Exception.Message) ([ConsoleColor]::Yellow)
    }

    return $list.ToArray()
}

function Save-PinnedBackups {
    param([object[]]$Entries)
    $path = Get-PinnedBackupsPath
    $normalized = New-Object System.Collections.Generic.List[object]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($e in @($Entries)) {
        if ($null -eq $e) { continue }
        $fn = [System.IO.Path]::GetFileName([string]$e.fileName)
        if ([string]::IsNullOrWhiteSpace($fn)) { continue }
        if ($seen.Add($fn)) {
            $normalized.Add([PSCustomObject]@{
                fileName  = $fn
                reason    = if ($null -ne $e.reason) { [string]$e.reason } else { '' }
                pinnedUtc = if ($null -ne $e.pinnedUtc) { [string]$e.pinnedUtc } else { (Get-Date).ToUniversalTime().ToString('o') }
            })
        }
    }

    # Всегда сериализуем как JSON-массив (даже если 0 или 1 элемент)
    $json = ConvertTo-Json -InputObject @($normalized.ToArray()) -Depth 4
    if ([string]::IsNullOrWhiteSpace($json)) { $json = '[]' }
    $tmp = $path + '.tmp'
    [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    Move-Item -LiteralPath $tmp -Destination $path -Force
}

function Get-PinnedLookup {
    $map = @{}
    foreach ($p in @(Read-PinnedBackups)) {
        if ($null -eq $p) { continue }
        $map[$p.fileName.ToLowerInvariant()] = $p
    }
    return $map
}

function Add-PinnedArchives {
    param(
        [string[]]$FileNames,
        [string]$PinReason
    )
    $current = New-Object System.Collections.Generic.List[object]
    $byName = @{}
    foreach ($p in @(Read-PinnedBackups)) {
        if ($null -eq $p) { continue }
        $current.Add($p)
        $byName[$p.fileName.ToLowerInvariant()] = $p
    }

    $added = New-Object System.Collections.Generic.List[string]
    $alreadyPinned = New-Object System.Collections.Generic.List[string]
    $effectiveReason = if ([string]::IsNullOrWhiteSpace($PinReason)) { 'manual' } else { $PinReason.Trim() }
    $utcNow = (Get-Date).ToUniversalTime().ToString('o')

    foreach ($raw in @($FileNames)) {
        if ([string]::IsNullOrWhiteSpace($raw)) { continue }
        $leaf = [System.IO.Path]::GetFileName($raw.Trim())
        $key = $leaf.ToLowerInvariant()
        if ($byName.ContainsKey($key)) {
            $alreadyPinned.Add($leaf)
            if (-not [string]::IsNullOrWhiteSpace($PinReason)) {
                $byName[$key].reason = $effectiveReason
                $byName[$key].pinnedUtc = $utcNow
            }
        } else {
            $entry = [PSCustomObject]@{
                fileName  = $leaf
                reason    = $effectiveReason
                pinnedUtc = $utcNow
            }
            $current.Add($entry)
            $byName[$key] = $entry
            $added.Add($leaf)
        }
    }

    Save-PinnedBackups -Entries @($current.ToArray())

    return [PSCustomObject]@{
        ok            = $true
        action        = 'Pin'
        reason        = $effectiveReason
        addedCount    = $added.Count
        added         = @($added)
        alreadyPinned = @($alreadyPinned)
        totalPinned   = $current.Count
        metadataFile  = (Get-PinnedBackupsPath)
    }
}

function Remove-PinnedArchive {
    param([string]$ArchiveName)
    $leaf = [System.IO.Path]::GetFileName($ArchiveName.Trim())
    $current = @(Read-PinnedBackups)
    $kept = New-Object System.Collections.Generic.List[object]
    $removed = $false

    foreach ($p in $current) {
        if ($p.fileName -ieq $leaf) {
            $removed = $true
        } else {
            $kept.Add($p)
        }
    }

    if ($removed) {
        Save-PinnedBackups -Entries @($kept.ToArray())
    }

    return [PSCustomObject]@{
        ok           = $true
        action       = 'Unpin'
        fileName     = $leaf
        removed      = $removed
        totalPinned  = $kept.Count
        metadataFile = (Get-PinnedBackupsPath)
    }
}

function Get-BackupListInternal {
    $list = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $BackupsDir)) { return $list }

    $pinnedMap = Get-PinnedLookup
    $zips = @(Get-ChildItem -LiteralPath $BackupsDir -Filter '*.zip' -File -Force | Sort-Object LastWriteTime -Descending)
    foreach ($z in $zips) {
        $wName = ''
        $tagVal = 'manual'
        $dateText = $z.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss')
        if ($z.BaseName -match '^(?<world>.+)_(?<dt>\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})_(?<tag>[a-zA-Z0-9-]+)$') {
            $wName = $Matches['world']
            $tagVal = $Matches['tag'].ToLowerInvariant()
            try {
                $parsed = [DateTime]::ParseExact($Matches['dt'], 'yyyy-MM-dd_HH-mm-ss', [System.Globalization.CultureInfo]::InvariantCulture)
                $dateText = $parsed.ToString('yyyy-MM-dd HH:mm:ss')
            } catch { }
        }
        $key = $z.Name.ToLowerInvariant()
        $isPinned = $pinnedMap.ContainsKey($key)
        $pinReason = if ($isPinned) { [string]$pinnedMap[$key].reason } else { '' }
        $list.Add([PSCustomObject]@{
            fileName      = $z.Name
            fullPath      = $z.FullName
            worldName     = $wName
            tag           = $tagVal
            createdLocal  = $dateText
            lastWriteUtc  = $z.LastWriteTimeUtc.ToString('o')
            sizeBytes     = $z.Length
            sizeMB        = [Math]::Round($z.Length / 1MB, 3)
            isPinned      = $isPinned
            pinReason     = $pinReason
        })
    }
    return $list.ToArray()
}

function Invoke-BackupRotation {
    param(
        [string]$TargetWorldName,
        [int]$KeepLimit
    )
    $removed = New-Object System.Collections.Generic.List[string]
    if ($KeepLimit -le 0) { return ,$removed }

    $all = @(Get-BackupListInternal | Where-Object { $_.worldName -ieq $TargetWorldName })
    $autoTags = @('auto', 'prestart', 'poststop')

    # 1. Ротируем только незакреплённые автоматические архивы, если общее число архивов мира превышает KeepLimit
    $autoBackups = @($all | Where-Object { ($autoTags -contains $_.tag) -and (-not $_.isPinned) } | Sort-Object lastWriteUtc -Descending)
    if ($all.Count -gt $KeepLimit -and $autoBackups.Count -gt 0) {
        $toDeleteCount = [Math]::Min($all.Count - $KeepLimit, $autoBackups.Count)
        # Удаляем самые старые незакреплённые автоматические архивы
        $oldestAuto = @($autoBackups | Sort-Object lastWriteUtc | Select-Object -First $toDeleteCount)
        foreach ($old in $oldestAuto) {
            try {
                Remove-Item -LiteralPath $old.fullPath -Force
                $removed.Add($old.fileName)
            } catch { }
        }
    }

    # Всегда возвращаем массив без обёртки, чтобы Where-Object работал в PS 5.1
    return $removed.ToArray()
}

function New-WorldBackupArchive {
    param(
        [string]$TargetWorldName,
        [string]$ArchiveTag,
        [bool]$SkipSave
    )

    $liveSaveNote = 'не требовался (сервер остановлен)'
    if (-not $SkipSave -and (Test-ValheimServerRunning)) {
        Write-Info "[INFO] Сервер запущен - запрашиваю сохранение мира через ValheimPanelBridge..." ([ConsoleColor]::Cyan)
        $saveRes = Invoke-BridgeLiveSave
        if ($saveRes.Success) {
            $liveSaveNote = $saveRes.Message
            Write-Info ("[OK]   Мир сохранён перед бэкапом: {0}" -f $saveRes.Message) ([ConsoleColor]::Green)
            Start-Sleep -Milliseconds 350
        } else {
            $liveSaveNote = "мост недоступен ($($saveRes.Message)), упаковка с FileShare.ReadWrite"
            Write-Info ("[WARN] {0}" -f $liveSaveNote) ([ConsoleColor]::Yellow)
        }
    }

    $src = Get-WorldSourceFiles -TargetWorldName $TargetWorldName
    if ($src.Files.Count -eq 0) {
        throw "Файлы мира '$TargetWorldName' не найдены в '$WorldsDir'"
    }

    $stamp = (Get-Date).ToString('yyyy-MM-dd_HH-mm-ss')
    $zipName = "{0}_{1}_{2}.zip" -f $TargetWorldName, $stamp, $ArchiveTag
    $zipPath = Join-Path $BackupsDir $zipName
    # Защита от совпадения имени при двух бэкапах в одну секунду
    $suffixIdx = 1
    while (Test-Path -LiteralPath $zipPath) {
        $zipName = "{0}_{1}_{2}-{3}.zip" -f $TargetWorldName, $stamp, $ArchiveTag, $suffixIdx
        $zipPath = Join-Path $BackupsDir $zipName
        $suffixIdx++
    }
    $tmpPath = $zipPath + '.tmp'

    $manifestFiles = New-Object System.Collections.Generic.List[object]
    $totalRawBytes = [long]0

    try {
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force }

        $outFs = New-Object System.IO.FileStream($tmpPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $archive = New-Object System.IO.Compression.ZipArchive($outFs, [System.IO.Compression.ZipArchiveMode]::Create, $false, [System.Text.Encoding]::UTF8)
            try {
                foreach ($item in $src.Files) {
                    $entry = $archive.CreateEntry($item.EntryName, [System.IO.Compression.CompressionLevel]::Optimal)
                    $inFs = New-Object System.IO.FileStream(
                        $item.FullPath,
                        [System.IO.FileMode]::Open,
                        [System.IO.FileAccess]::Read,
                        ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete)
                    )
                    try {
                        $es = $entry.Open()
                        try {
                            $inFs.CopyTo($es, 65536)
                        } finally {
                            $es.Dispose()
                        }
                    } finally {
                        $inFs.Dispose()
                    }

                    $totalRawBytes += [long]$item.Length
                    $manifestFiles.Add([PSCustomObject]@{
                        entry = $item.EntryName
                        bytes = $item.Length
                    })
                }

                # Добавляем манифест архива
                $manifestObj = [PSCustomObject]@{
                    schemaVersion = 1
                    worldName     = $TargetWorldName
                    tag           = $ArchiveTag
                    createdUtc    = (Get-Date).ToUniversalTime().ToString('o')
                    hasV1Folder   = $src.HasV1Folder
                    hasLegacy     = $src.HasLegacy
                    fileCount     = $manifestFiles.Count
                    totalRawBytes = $totalRawBytes
                    files         = $manifestFiles
                }
                $manifestJson = $manifestObj | ConvertTo-Json -Depth 5
                $mEntry = $archive.CreateEntry('backup_manifest.json', [System.IO.Compression.CompressionLevel]::Optimal)
                $mStream = $mEntry.Open()
                try {
                    $bytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($manifestJson)
                    $mStream.Write($bytes, 0, $bytes.Length)
                } finally {
                    $mStream.Dispose()
                }
            } finally {
                $archive.Dispose()
            }
        } finally {
            $outFs.Dispose()
        }

        Move-Item -LiteralPath $tmpPath -Destination $zipPath -Force
    } catch {
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue }
        throw
    }

    $zipInfo = Get-Item -LiteralPath $zipPath
    $pruned = @(Invoke-BackupRotation -TargetWorldName $TargetWorldName -KeepLimit $MaxKeep)

    return [PSCustomObject]@{
        ok            = $true
        action        = 'Backup'
        worldName     = $TargetWorldName
        tag           = $ArchiveTag
        fileName      = $zipInfo.Name
        fullPath      = $zipInfo.FullName
        fileCount     = $manifestFiles.Count
        sizeBytes     = $zipInfo.Length
        sizeMB        = [Math]::Round($zipInfo.Length / 1MB, 3)
        liveSaveNote  = $liveSaveNote
        prunedCount   = $pruned.Count
        prunedFiles   = @($pruned)
    }
}

function Restore-WorldBackupArchive {
    param([string]$ArchivePath)

    if (Test-ValheimServerRunning) {
        Write-Info '[ERROR] Восстановление мира ЗАПРЕЩЕНО при запущенном процессе valheim_server.exe! Сначала остановите сервер.' ([ConsoleColor]::Red)
        exit 2
    }

    if ([string]::IsNullOrWhiteSpace($ArchivePath)) {
        throw 'Не указан параметр -BackupFile для восстановления.'
    }

    $resolvedZip = $ArchivePath
    if (-not [System.IO.Path]::IsPathRooted($resolvedZip)) {
        $resolvedZip = Join-Path $BackupsDir $ArchivePath
    }
    if (-not (Test-Path -LiteralPath $resolvedZip -PathType Leaf)) {
        throw "Файл бэкапа не найден: $resolvedZip"
    }

    # 1. Проверяем целостность ZIP и извлекаем метаданные мира
    $targetWorld = $WorldName
    $hasWorldPayload = $false
    $archiveEntries = New-Object System.Collections.Generic.List[string]

    $zip = [System.IO.Compression.ZipFile]::OpenRead($resolvedZip)
    try {
        foreach ($e in $zip.Entries) {
            if ($e.FullName -ieq 'backup_manifest.json') {
                $sr = New-Object System.IO.StreamReader($e.Open(), [System.Text.Encoding]::UTF8)
                try {
                    $mObj = $sr.ReadToEnd() | ConvertFrom-Json
                    if ($mObj -and $mObj.worldName) { $targetWorld = [string]$mObj.worldName }
                } finally { $sr.Dispose() }
                continue
            }
            if ([string]::IsNullOrEmpty($e.Name)) { continue }
            $archiveEntries.Add($e.FullName)
            if ($e.Name -match '\.(fwl2|db2|fwl|db|chunk)$') {
                $hasWorldPayload = $true
            }
        }
    } finally {
        $zip.Dispose()
    }

    if (-not $hasWorldPayload) {
        throw "Архив '$resolvedZip' не содержит файлов мира Valheim (.fwl2/.db2/.fwl/.db)."
    }

    # 2. Делаем обязательный страховочный бэкап текущего состояния мира (prerestore)
    $safetyBackup = $null
    $currentSrc = Get-WorldSourceFiles -TargetWorldName $targetWorld
    if ($currentSrc.Files.Count -gt 0) {
        Write-Info "[INFO] Создаю страховочный бэкап текущего состояния мира '$targetWorld' (тег: prerestore)..." ([ConsoleColor]::Cyan)
        $safetyBackup = New-WorldBackupArchive -TargetWorldName $targetWorld -ArchiveTag 'prerestore' -SkipSave $true
        Write-Info ("[OK]   Страховочный бэкап создан: {0}" -f $safetyBackup.fileName) ([ConsoleColor]::Green)
    }

    # 3. Очищаем старые файлы целевого мира и распаковываем архив
    if (-not (Test-Path -LiteralPath $WorldsDir)) {
        $null = New-Item -ItemType Directory -Path $WorldsDir -Force
    }
    $worldsDirFull = [System.IO.Path]::GetFullPath($WorldsDir).TrimEnd('\', '/') + '\'

    $v1TargetDir = Join-Path $WorldsDir $targetWorld
    if (Test-Path -LiteralPath $v1TargetDir -PathType Container) {
        Remove-Item -LiteralPath $v1TargetDir -Recurse -Force
    }
    foreach ($ext in @('.fwl', '.db')) {
        $lf = Join-Path $WorldsDir ($targetWorld + $ext)
        if (Test-Path -LiteralPath $lf -PathType Leaf) {
            Remove-Item -LiteralPath $lf -Force
        }
    }

    $restoredCount = 0
    $zip2 = [System.IO.Compression.ZipFile]::OpenRead($resolvedZip)
    try {
        foreach ($e in $zip2.Entries) {
            if ($e.FullName -ieq 'backup_manifest.json') { continue }
            if ([string]::IsNullOrEmpty($e.Name)) { continue }

            $rel = $e.FullName.Replace('/', '\').TrimStart('\')
            $destPath = [System.IO.Path]::GetFullPath((Join-Path $WorldsDir $rel))
            if (-not $destPath.StartsWith($worldsDirFull, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Обнаружен небезопасный путь внутри архива: $($e.FullName)"
            }

            $destParent = Split-Path -Path $destPath -Parent
            if (-not (Test-Path -LiteralPath $destParent)) {
                $null = New-Item -ItemType Directory -Path $destParent -Force
            }

            $inS = $e.Open()
            try {
                $outS = New-Object System.IO.FileStream($destPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                try {
                    $inS.CopyTo($outS, 65536)
                } finally { $outS.Dispose() }
            } finally { $inS.Dispose() }
            $restoredCount++
        }
    } finally {
        $zip2.Dispose()
    }

    return [PSCustomObject]@{
        ok             = $true
        action         = 'Restore'
        worldName      = $targetWorld
        sourceArchive  = (Split-Path -Path $resolvedZip -Leaf)
        restoredFiles  = $restoredCount
        safetyBackup   = if ($safetyBackup) { $safetyBackup.fileName } else { '' }
    }
}

try {
    # Операции закрепления/открепления могут вызываться как с -Action Pin, так и напрямую флагами без -Action
    $hasPinOp = ($PinLatest -gt 0) -or (-not [string]::IsNullOrWhiteSpace($PinArchive)) -or (-not [string]::IsNullOrWhiteSpace($UnpinArchive))
    if ($hasPinOp -or $Action -eq 'Pin') {
        if (-not [string]::IsNullOrWhiteSpace($UnpinArchive)) {
            $res = Remove-PinnedArchive -ArchiveName $UnpinArchive
            if ($JsonOutput) {
                $res | ConvertTo-Json -Depth 4
            } else {
                if ($res.removed) {
                    Write-Info ("[OK] Архив откреплён: {0} (осталось закреплённых: {1})" -f $res.fileName, $res.totalPinned) ([ConsoleColor]::Green)
                } else {
                    Write-Info ("[INFO] Архив не был закреплён: {0}" -f $res.fileName) ([ConsoleColor]::Yellow)
                }
            }
            exit 0
        }

        if (-not [string]::IsNullOrWhiteSpace($PinArchive)) {
            $leaf = [System.IO.Path]::GetFileName($PinArchive.Trim())
            $full = if ([System.IO.Path]::IsPathRooted($PinArchive.Trim())) { $PinArchive.Trim() } else { Join-Path $BackupsDir $leaf }
            if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
                throw "Архив для закрепления не найден: $full"
            }
            $res = Add-PinnedArchives -FileNames @($leaf) -PinReason $Reason
            if ($JsonOutput) {
                $res | ConvertTo-Json -Depth 4
            } else {
                Write-Info ("[OK] Архив закреплён: {0} (причина: {1}, всего закреплённых: {2})" -f $leaf, $res.reason, $res.totalPinned) ([ConsoleColor]::Green)
            }
            exit 0
        }

        if ($PinLatest -gt 0) {
            $worldBackups = @(Get-BackupListInternal | Where-Object { $_.worldName -ieq $WorldName } | Sort-Object lastWriteUtc -Descending | Select-Object -First $PinLatest)
            $names = @($worldBackups | ForEach-Object { $_.fileName })
            $res = Add-PinnedArchives -FileNames $names -PinReason $Reason
            if ($JsonOutput) {
                $res | ConvertTo-Json -Depth 4
            } else {
                Write-Info ("[OK] Закреплено последних архивов мира '{0}': {1} новых, {2} уже были закреплены (всего: {3})" -f $WorldName, $res.addedCount, $res.alreadyPinned.Count, $res.totalPinned) ([ConsoleColor]::Green)
            }
            exit 0
        }

        throw 'Для -Action Pin укажите -PinLatest <N>, -PinArchive <имя> или -UnpinArchive <имя>.'
    }

    switch ($Action) {
        'List' {
            $items = @(Get-BackupListInternal)
            if ($JsonOutput) {
                $items | ConvertTo-Json -Depth 4
            } else {
                Write-Info ("Найдено бэкапов в {0}: {1}" -f $BackupsDir, $items.Count) ([ConsoleColor]::Cyan)
                foreach ($it in $items) {
                    $pinBadge = if ($it.isPinned) { '[PIN] ' } else { '      ' }
                    Write-Info ("  {0}{1,-48} [{2,-10}] {3,8:N3} МБ  ({4})" -f $pinBadge, $it.fileName, $it.tag, $it.sizeMB, $it.createdLocal)
                }
            }
            exit 0
        }
        'Prune' {
            $removed = @(Invoke-BackupRotation -TargetWorldName $WorldName -KeepLimit $MaxKeep)
            if ($JsonOutput) {
                [PSCustomObject]@{ ok = $true; action = 'Prune'; removedCount = $removed.Count; removed = @($removed) } | ConvertTo-Json -Depth 4
            } else {
                Write-Info ("Ротация бэкапов мира '{0}' (лимит {1}): удалено {2}" -f $WorldName, $MaxKeep, $removed.Count) ([ConsoleColor]::Cyan)
            }
            exit 0
        }
        'Backup' {
            $res = New-WorldBackupArchive -TargetWorldName $WorldName -ArchiveTag $Tag -SkipSave ([bool]$SkipLiveSave)
            if ($JsonOutput) {
                $res | ConvertTo-Json -Depth 5
            } else {
                Write-Info ("[OK] Бэкап мира '{0}' создан: {1} ({2} файлов, {3:N3} МБ, тег: {4})" -f `
                    $res.worldName, $res.fileName, $res.fileCount, $res.sizeMB, $res.tag) ([ConsoleColor]::Green)
                if ($res.prunedCount -gt 0) {
                    Write-Info ("[INFO] Ротация: удалено старых авто-архивов: {0}" -f $res.prunedCount) ([ConsoleColor]::DarkGray)
                }
            }
            exit 0
        }
        'Restore' {
            $res = Restore-WorldBackupArchive -ArchivePath $BackupFile
            if ($JsonOutput) {
                $res | ConvertTo-Json -Depth 5
            } else {
                Write-Info ("[OK] Мир '{0}' восстановлен из {1} (файлов: {2}; страховочный бэкап: {3})" -f `
                    $res.worldName, $res.sourceArchive, $res.restoredFiles, $res.safetyBackup) ([ConsoleColor]::Green)
            }
            exit 0
        }
    }
} catch {
    if ($JsonOutput) {
        [PSCustomObject]@{ ok = $false; action = $Action; error = $_.Exception.Message } | ConvertTo-Json -Depth 3
    } else {
        Write-Host ("[ERROR] {0}" -f $_.Exception.Message) -ForegroundColor Red
    }
    exit 1
}
