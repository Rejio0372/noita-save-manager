<#
.SYNOPSIS
    Noita 自动存档 / 读档 / 平行世界分析与重置管理工具
.DESCRIPTION
    使用 robocopy 多线程镜像快速备份与恢复 Noita 的 save00 存档，
    并集成便携引擎 NoitaWorldTool.dll 实现世界存档分析、选择性平行世界重置、
    存档瘦身、静态一致性验证与并发互斥保护。
.EXAMPLE
    .\noita-save.ps1
    .\noita-save.ps1 -Action analyze
    .\noita-save.ps1 -Action resetworld -Direction East -From 1 -To 8 -DryRun
    .\noita-save.ps1 -Action resetworld -Direction East -NoDeploy
    .\noita-save.ps1 -Action verify -BeforeDir ".\backups\before" -AfterDir ".\backups\_work_candidate" -Direction East
    .\noita-save.ps1 -Action deploy
#>

[CmdletBinding()]
param(
    [ValidateSet("menu", "save", "load", "quickload", "list", "watch", "rollback", "delete", "analyze", "resetworld", "verify", "deploy", "perks", "reduceperk", "upgradewand", "findentity", "map")]
    [string]$Action = "menu",

    [string]$Name = "",

    [int]$MaxAutoBackups = 20,

    [string]$BackupDir = "",

    [string]$SaveDir = "",

    [string]$NoitaDir = "",

    [string]$PerkId = "",

    [int]$TargetStacks = -1,

    [string]$Wand = "",

    [double]$ManaMax = -1,

    [double]$ManaCharge = -1,

    [int]$Capacity = -1,

    [double]$CastDelay = [double]::NaN,

    [double]$ReloadTime = [double]::NaN,

    [ValidateSet("All", "Boss", "Enemy", "Wand", "Item")]
    [string]$Category = "All",

    [string]$Query = "",

    [int]$Limit = 30,

    [int]$Radius = 3,

    [switch]$ExportMap,

    [ValidateSet("", "East", "West", "All", "Custom")]
    [string]$Direction = "",

    [int]$From = 0,

    [int]$To = 0,

    [int[]]$Worlds = @(),

    [ValidateSet("Full", "Trim")]
    [string]$Mode = "Full",

    [switch]$DryRun,

    [switch]$NoDeploy,

    [string]$WorkDir = "",

    [string]$BeforeDir = "",

    [string]$AfterDir = "",

    [string]$ReportPath = "",

    [switch]$Json,

    [switch]$Force,

    [switch]$Launch
)

$ErrorActionPreference = "Stop"
try {
    [Console]::InputEncoding  = [System.Text.Encoding]::UTF8
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch {}
$OutputEncoding = [System.Text.Encoding]::UTF8

# ======================== 配置区 ========================
$NoitaRoot      = Join-Path $env:USERPROFILE "AppData\LocalLow\Nolla_Games_Noita"
$SaveSlotName   = "save00"
$SaveSourceDir  = if ($SaveDir) { $SaveDir } else { Join-Path $NoitaRoot $SaveSlotName }
$ScriptDir      = Split-Path -Parent $MyInvocation.MyCommand.Path
$ToolDllPath    = Join-Path $ScriptDir "tools\NoitaWorldTool.dll"
$ToolCsPath     = Join-Path $ScriptDir "tools\NoitaWorldTool.cs"
$BackupRoot     = if ($BackupDir) { $BackupDir } else { Join-Path $ScriptDir "backups" }
$RollbackDir    = Join-Path $BackupRoot "_before_restore"
$DefaultWorkDir = if ($WorkDir) { $WorkDir } else { Join-Path $BackupRoot "_work_candidate" }
$LockFilePath   = Join-Path $BackupRoot ".operation.lock"
$SteamAppId     = "881100"
$MetaFileName   = ".meta.json"
# ========================================================

$script:WorldEngineLoaded = $false

function Ensure-BackupRoot {
    if (-not (Test-Path $BackupRoot)) {
        New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
    }
}

function Ensure-WorldEngine {
    if ($script:WorldEngineLoaded) { return }
    if (-not (Test-Path $ToolDllPath)) {
        if (-not (Test-Path $ToolCsPath)) {
            throw "未找到世界分析引擎源码或组件：$ToolCsPath"
        }
        $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
        if (-not (Test-Path $csc)) {
            $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
        }
        if (-not (Test-Path $csc)) {
            throw "未找到 .NET Framework 4.0 编译器 csc.exe，请先手动编译 $ToolCsPath"
        }
        Write-Host "[Init] 首次运行，正在使用系统 .NET 编译器构建 NoitaWorldTool.dll ..." -ForegroundColor Cyan
        $compileOut = & $csc /nologo /target:library /optimize+ /out:$ToolDllPath `
            /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Xml.dll `
            $ToolCsPath 2>&1
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $ToolDllPath)) {
            throw "构建 NoitaWorldTool.dll 失败：`n$($compileOut -join "`n")"
        }
    }
    $bytes = [System.IO.File]::ReadAllBytes($ToolDllPath)
    [void][System.Reflection.Assembly]::Load($bytes)
    $script:WorldEngineLoaded = $true
}

# ======================== 并发互斥锁 ========================
function Test-OperationLocked {
    if (-not (Test-Path $LockFilePath)) { return $false }
    try {
        $info = Get-Content -Path $LockFilePath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($info.Pid -and ($info.Pid -ne $PID)) {
            $proc = Get-Process -Id $info.Pid -ErrorAction SilentlyContinue
            if ($proc) { return $true }
        }
        # Stale lock file from dead process
        Remove-Item -Path $LockFilePath -Force -ErrorAction SilentlyContinue
        return $false
    } catch {
        return $false
    }
}

function Enter-OperationLock([string]$OpName) {
    Ensure-BackupRoot
    if (Test-OperationLocked) {
        $info = Get-Content -Path $LockFilePath -Raw -Encoding UTF8 | ConvertFrom-Json
        throw "另一个维护操作正在进行中（PID=$($info.Pid), 操作=$($info.Operation), 开始于=$($info.StartedAt)），请稍候再试。"
    }
    $lockObj = [ordered]@{
        Pid       = $PID
        Operation = $OpName
        StartedAt = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    }
    $lockObj | ConvertTo-Json | Set-Content -Path $LockFilePath -Encoding UTF8
}

function Exit-OperationLock {
    if (Test-Path $LockFilePath) {
        try {
            $info = Get-Content -Path $LockFilePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($info.Pid -eq $PID) {
                Remove-Item -Path $LockFilePath -Force -ErrorAction SilentlyContinue
            }
        } catch {
            Remove-Item -Path $LockFilePath -Force -ErrorAction SilentlyContinue
        }
    }
}

# ======================== 进程与文件辅助 ========================
function Get-NoitaProcess {
    return Get-Process -Name "noita" -ErrorAction SilentlyContinue
}

function Stop-NoitaProcess {
    $procs = Get-NoitaProcess
    if (-not $procs) { return $true }

    Write-Host "正在关闭 Noita 进程..." -ForegroundColor Yellow
    foreach ($p in $procs) {
        try { $p.CloseMainWindow() | Out-Null } catch {}
    }

    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-NoitaProcess) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }

    $procs = Get-NoitaProcess
    if ($procs) {
        Write-Host "游戏未响应优雅关闭，正在强制结束进程..." -ForegroundColor Yellow
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 1
    }

    return (-not (Get-NoitaProcess))
}

function Start-NoitaGame {
    Write-Host "正在通过 Steam 启动 Noita..." -ForegroundColor Cyan
    Start-Process "steam://rungameid/$SteamAppId"
}

function Sanitize-Name([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return "" }
    $clean = $Raw.Trim() -replace '[\\/:*?"<>|\s]+', '_'
    $clean = $clean.Trim('_')
    if ($clean.Length -gt 60) { $clean = $clean.Substring(0, 60) }
    return $clean
}

function Invoke-RobocopyMirror {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string[]]$ExcludeFiles = @()
    )

    if (-not (Test-Path $Destination)) {
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    }

    $argsList = @(
        $Source,
        $Destination,
        "/MIR",
        "/MT:16",
        "/R:2",
        "/W:1",
        "/NFL", "/NDL", "/NJH", "/NJS", "/NC", "/NS", "/NP"
    )
    if ($ExcludeFiles.Count -gt 0) {
        $argsList += "/XF"
        $argsList += $ExcludeFiles
    }

    & robocopy @argsList | Out-Null
    $code = $LASTEXITCODE
    if ($code -ge 8) {
        throw "robocopy 同步失败（退出码 $code）：$Source -> $Destination"
    }
}

function Get-DirStats([string]$Path) {
    if (-not (Test-Path $Path)) {
        return [PSCustomObject]@{ FileCount = 0; SizeMB = 0 }
    }
    $files = Get-ChildItem -Path $Path -Recurse -File -ErrorAction SilentlyContinue
    $count = ($files | Measure-Object).Count
    $bytes = ($files | Measure-Object -Property Length -Sum).Sum
    if (-not $bytes) { $bytes = 0 }
    return [PSCustomObject]@{
        FileCount = $count
        SizeMB    = [math]::Round($bytes / 1MB, 2)
    }
}

function Test-BackupIntegrity([string]$DirPath) {
    $required = @(
        "player.xml",
        "world_state.xml",
        "world\world_pixel_scenes.bin",
        "world\.stream_info"
    )
    foreach ($rel in $required) {
        $fp = Join-Path $DirPath $rel
        if (-not (Test-Path $fp) -or ((Get-Item $fp).Length -le 0)) {
            return [PSCustomObject]@{ Ok = $false; Reason = "缺少或空文件：$rel" }
        }
    }
    return [PSCustomObject]@{ Ok = $true; Reason = "完整" }
}

# ======================== 备份列表与管理 ========================
function Get-BackupList {
    Ensure-BackupRoot
    $dirs = Get-ChildItem -Path $BackupRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike "_*" } |
        Sort-Object LastWriteTime -Descending

    $list = @()
    foreach ($d in $dirs) {
        $metaPath = Join-Path $d.FullName $MetaFileName
        $type = "manual"
        $note = ""
        $protected = $false
        $createdAt = $d.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
        $sizeMB = $null

        if (Test-Path $metaPath) {
            try {
                $meta = Get-Content -Path $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($meta.Type)      { $type = $meta.Type }
                if ($meta.Note)      { $note = $meta.Note }
                if ($meta.Protected) { $protected = [bool]$meta.Protected }
                if ($meta.CreatedAt) { $createdAt = $meta.CreatedAt }
                if ($null -ne $meta.SizeMB) { $sizeMB = $meta.SizeMB }
            } catch {}
        }
        if ($type -eq "pre-reset") { $protected = $true }

        $list += [PSCustomObject]@{
            Name      = $d.Name
            FullPath  = $d.FullName
            Type      = $type
            Protected = $protected
            Note      = $note
            CreatedAt = $createdAt
            SizeMB    = $sizeMB
        }
    }
    return $list
}

function Show-BackupList {
    $list = Get-BackupList
    if ($list.Count -eq 0) {
        Write-Host "当前没有任何备份存档。" -ForegroundColor DarkYellow
        return $list
    }

    Write-Host ""
    Write-Host ("{0,-4} {1,-10} {2,-20} {3,-10} {4}" -f "编号", "类型", "时间", "大小(MB)", "名称 / 备注") -ForegroundColor Cyan
    Write-Host ("-" * 82) -ForegroundColor DarkGray
    for ($i = 0; $i -lt $list.Count; $i++) {
        $item = $list[$i]
        $tag = switch ($item.Type) {
            "auto"      { "[自动]" }
            "pre-reset" { "[重置前*]" }
            default     { "[手动]" }
        }
        $size = if ($null -ne $item.SizeMB) { "{0:N2}" -f $item.SizeMB } else { "-" }
        $desc = if ($item.Note) { "$($item.Name)  ($($item.Note))" } else { $item.Name }
        $color = switch ($item.Type) {
            "auto"      { "Gray" }
            "pre-reset" { "Yellow" }
            default     { "White" }
        }
        Write-Host ("{0,-4} {1,-10} {2,-20} {3,-10} {4}" -f ($i + 1), $tag, $item.CreatedAt, $size, $desc) -ForegroundColor $color
    }
    Write-Host ""
    return $list
}

function Prune-AutoBackups([int]$KeepCount) {
    if ($KeepCount -le 0) { return }
    # Strictly only prune non-protected auto backups; pre-reset & manual are never pruned
    $autos = @(Get-BackupList | Where-Object { $_.Type -eq "auto" -and (-not $_.Protected) })
    if ($autos.Count -le $KeepCount) { return }

    $toDelete = $autos | Select-Object -Skip $KeepCount
    foreach ($old in $toDelete) {
        if ($old.FullPath) {
            Remove-Item -Path $old.FullPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Invoke-SaveBackup {
    param(
        [string]$Note = "",
        [ValidateSet("manual", "auto", "pre-reset")]
        [string]$Type = "manual",
        [string]$CustomFolderName = "",
        [switch]$ForceRun,
        [switch]$ReturnPath
    )

    if (-not (Test-Path $SaveSourceDir)) {
        Write-Host "未找到存档目录：$SaveSourceDir" -ForegroundColor Red
        return $null
    }

    if ((Get-NoitaProcess) -and (-not $ForceRun)) {
        Write-Host "警告：检测到 Noita 正在运行！" -ForegroundColor Yellow
        Write-Host "建议先在游戏内点击「保存并退出」，否则备份可能不是最新状态或文件不完整。" -ForegroundColor Yellow
        $ans = Read-Host "仍要强制备份当前磁盘文件吗？(y/N)"
        if ($ans -notin @("y", "Y", "yes", "YES")) {
            Write-Host "已取消存档。" -ForegroundColor DarkGray
            return $null
        }
    }

    Ensure-BackupRoot
    if ($CustomFolderName) {
        $folderName = Sanitize-Name $CustomFolderName
    } else {
        $stamp = if ($Type -eq "pre-reset") { Get-Date -Format "yyyyMMdd-HHmmss" } else { Get-Date -Format "yyyyMMdd_HHmmss" }
        $safeNote = Sanitize-Name $Note
        $folderName = switch ($Type) {
            "auto"      { if ($safeNote) { "${stamp}_auto_${safeNote}" } else { "${stamp}_auto" } }
            "pre-reset" { if ($safeNote) { "${stamp}_pre-reset_${safeNote}" } else { "${stamp}_pre-reset" } }
            default     { if ($safeNote) { "${stamp}_${safeNote}" } else { "${stamp}_manual" } }
        }
    }

    $destDir = Join-Path $BackupRoot $folderName
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host "正在备份 $SaveSlotName -> $folderName ..." -ForegroundColor Cyan

    Invoke-RobocopyMirror -Source $SaveSourceDir -Destination $destDir -ExcludeFiles @("steam_autocloud.vdf")

    $integrity = Test-BackupIntegrity $destDir
    if (-not $integrity.Ok) {
        throw "备份完整性校验失败：$($integrity.Reason)"
    }

    $stats = Get-DirStats $destDir
    $meta = [ordered]@{
        Type      = $Type
        Protected = ($Type -eq "pre-reset")
        Note      = $Note
        CreatedAt = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
        FileCount = $stats.FileCount
        SizeMB    = $stats.SizeMB
        Source    = $SaveSourceDir
    }
    $meta | ConvertTo-Json | Set-Content -Path (Join-Path $destDir $MetaFileName) -Encoding UTF8

    if ($Type -eq "auto") {
        Prune-AutoBackups -KeepCount $MaxAutoBackups
    }

    $sw.Stop()
    Write-Host ("存档完成！文件数：{0}，大小：{1:N2} MB，耗时：{2:N2} 秒（完整性校验通过）" -f $stats.FileCount, $stats.SizeMB, $sw.Elapsed.TotalSeconds) -ForegroundColor Green
    if ($ReturnPath) { return $destDir }
    return $true
}

function Invoke-LoadBackup {
    param(
        [Parameter(Mandatory)][string]$TargetDir,
        [string]$DisplayName = "",
        [switch]$ForceRun,
        [switch]$LaunchAfter
    )

    if (-not (Test-Path $TargetDir)) {
        Write-Host "备份目录不存在：$TargetDir" -ForegroundColor Red
        return $false
    }

    if (Get-NoitaProcess) {
        if ($ForceRun) {
            if (-not (Stop-NoitaProcess)) {
                Write-Host "无法关闭 Noita 进程，已中止读档。" -ForegroundColor Red
                return $false
            }
        } else {
            Write-Host "检测到 Noita 正在运行，读档前必须关闭游戏。" -ForegroundColor Yellow
            $ans = Read-Host "是否立即关闭 Noita 并继续读档？(Y/n)"
            if ($ans -in @("n", "N", "no", "NO")) {
                Write-Host "已取消读档。" -ForegroundColor DarkGray
                return $false
            }
            if (-not (Stop-NoitaProcess)) {
                Write-Host "无法关闭 Noita 进程，已中止读档。" -ForegroundColor Red
                return $false
            }
        }
    }

    Ensure-BackupRoot
    Enter-OperationLock "LoadBackup:$DisplayName"
    try {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()

        if (Test-Path $SaveSourceDir) {
            Write-Host "正在保存当前进度到回滚槽 (_before_restore)..." -ForegroundColor DarkCyan
            Invoke-RobocopyMirror -Source $SaveSourceDir -Destination $RollbackDir -ExcludeFiles @("steam_autocloud.vdf")
        }

        $label = if ($DisplayName) { $DisplayName } else { Split-Path -Leaf $TargetDir }
        Write-Host "正在恢复存档：$label -> $SaveSlotName ..." -ForegroundColor Cyan
        Invoke-RobocopyMirror -Source $TargetDir -Destination $SaveSourceDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")

        $sw.Stop()
        Write-Host ("读档完成！耗时：{0:N2} 秒（如需撤回，可执行回滚功能）" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green

        if ($LaunchAfter) {
            Start-NoitaGame
        }
        return $true
    } finally {
        Exit-OperationLock
    }
}

function Invoke-Rollback {
    param([switch]$ForceRun, [switch]$LaunchAfter)
    if (-not (Test-Path $RollbackDir)) {
        Write-Host "没有可撤回的记录（尚未执行过读档）。" -ForegroundColor Yellow
        return
    }
    Invoke-LoadBackup -TargetDir $RollbackDir -DisplayName "读档前状态 (_before_restore)" -ForceRun:$ForceRun -LaunchAfter:$LaunchAfter | Out-Null
}

# ======================== 世界分析 / 重置 / 验证 ========================
function Get-WorldAnalysis([string]$TargetSaveDir = $SaveSourceDir) {
    Ensure-WorldEngine
    $raw = [NoitaWorldTool.Program]::AnalyzeJson($TargetSaveDir)
    return ($raw | ConvertFrom-Json)
}

function Format-PwRangeTag([int[]]$PwList) {
    $sorted = $PwList | Sort-Object -Unique
    if ($sorted.Count -eq 0) { return "None" }
    $allEast = ($sorted | Where-Object { $_ -le 0 }).Count -eq 0
    $allWest = ($sorted | Where-Object { $_ -ge 0 }).Count -eq 0
    $isContig = $true
    for ($i = 1; $i -lt $sorted.Count; $i++) {
        if ($sorted[$i] -ne $sorted[$i - 1] + 1) { $isContig = $false; break }
    }
    if ($allEast -and $isContig) {
        if ($sorted.Count -eq 1) { return ("East{0:D2}" -f $sorted[0]) }
        return ("East{0:D2}-East{1:D2}" -f $sorted[0], $sorted[-1])
    }
    if ($allWest -and $isContig) {
        $lo = [math]::Abs($sorted[-1]); $hi = [math]::Abs($sorted[0])
        if ($lo -eq $hi) { return ("West{0:D2}" -f $lo) }
        return ("West{0:D2}-West{1:D2}" -f $lo, $hi)
    }
    return ("PWs_" + ($sorted.Count) + "worlds")
}

function Resolve-TargetPWs {
    param(
        $Analysis,
        [string]$DirMode,
        [int]$RangeFrom,
        [int]$RangeTo,
        [int[]]$CustomWorlds
    )

    $result = @()
    if ($CustomWorlds -and $CustomWorlds.Count -gt 0) {
        $result = $CustomWorlds | Where-Object { $_ -ne 0 } | Sort-Object -Unique
        return $result
    }

    switch ($DirMode) {
        "East" {
            if ($RangeFrom -gt 0 -and $RangeTo -ge $RangeFrom) {
                $result = @($RangeFrom..$RangeTo)
            } elseif ($RangeFrom -gt 0 -and $RangeTo -eq 0) {
                $result = @($RangeFrom)
            } else {
                $result = @($Analysis.exploredEastPWs)
            }
        }
        "West" {
            if ($RangeFrom -gt 0 -and $RangeTo -ge $RangeFrom) {
                $result = @($RangeFrom..$RangeTo | ForEach-Object { -$_ }) | Sort-Object
            } elseif ($RangeFrom -gt 0 -and $RangeTo -eq 0) {
                $result = @(-$RangeFrom)
            } else {
                $result = @($Analysis.exploredWestPWs)
            }
        }
        "All" {
            $result = @($Analysis.exploredWestPWs) + @($Analysis.exploredEastPWs)
        }
        default {
            throw "请指定重置方向 (-Direction East|West|All) 或具体编号 (-Worlds)。"
        }
    }
    return @($result | Where-Object { $_ -ne 0 } | Sort-Object -Unique)
}

function Show-WorldAnalysis {
    param([string]$TargetSaveDir = $SaveSourceDir, [switch]$AsJson)

    $ana = Get-WorldAnalysis $TargetSaveDir
    if ($AsJson) {
        Write-Output ($ana | ConvertTo-Json -Depth 10)
        return $ana
    }

    Write-Host ""
    Write-Host "========================================================================" -ForegroundColor Cyan
    Write-Host "                        Noita 世界存档深度分析" -ForegroundColor Cyan
    Write-Host "========================================================================" -ForegroundColor Cyan
    Write-Host ("存档目录   ：{0}" -f $ana.saveDir) -ForegroundColor DarkGray
    Write-Host ("总大小/文件：{0:N2} MB / {1} 个文件（世界区块：{2} 个）" -f $ana.totalSizeMB, $ana.totalFiles, $ana.totalChunks) -ForegroundColor White
    Write-Host ("世界种子   ：{0}    |  NG+ 层数：{1}（单世界宽 {2} 区块 / {3} px）" -f $ana.worldSeed, $ana.ngPlus, $ana.worldWidthChunks, $ana.worldWidthPixels) -ForegroundColor Green
    Write-Host ("游戏时长   ：{0:N2} 小时  |  已拾取魔球：{1}  |  真菌转化：{2}" -f $ana.playtimeHours, $ana.globals.orbsFound, $ana.globals.fungalShifts)
    Write-Host ("玩家位置   ：({0}, {1}) -> 所在世界：{2} (PW={3})" -f $ana.player.x, $ana.player.y, $ana.player.pwLabel, $ana.player.pw) -ForegroundColor Yellow
    Write-Host ("生命 / 金币：HP {0} / {1}  |  金币：{2:N0}（累计消费：{3:N0}）" -f $ana.player.hpDisplay, $ana.player.maxHpDisplay, $ana.player.money, $ana.player.moneySpent)
    Write-Host ("刷新机状态 ：TEMPLE_PERK_REROLL_COUNT = {0}  |  圣山天赋数 = {1}" -f $ana.globals.TEMPLE_PERK_REROLL_COUNT, $ana.globals.TEMPLE_PERK_COUNT) -ForegroundColor Magenta
    Write-Host ("像素场景   ：pending={0}, placed={1}, backgrounds={2}  |  .stream_info 背景={3}" -f $ana.pixelScenes.pending, $ana.pixelScenes.placed, $ana.pixelScenes.backgrounds, $ana.streamInfoBgCount)

    # Key perks
    $keyPerkMap = [ordered]@{
        "STAINLESS_ARMOUR"         = "光洁铠甲"
        "SAVING_GRACE"             = "死里逃生"
        "REPELLING_CAPE"           = "驱散斗篷"
        "EXTRA_PERK"               = "额外天赋"
        "PERKS_LOTTERY"            = "天赋彩票"
        "EDIT_WANDS_EVERYWHERE"    = "随时编辑法杖"
        "UNLIMITED_SPELLS"         = "无限法术"
        "PEACE_WITH_GODS"          = "众神和平"
        "RESPAWN"                  = "额外生命"
        "SHIELD"                   = "永久护盾"
        "EXTRA_HP"                 = "额外生命上限"
        "PROTECTION_FIRE"          = "火焰免疫"
        "PROTECTION_EXPLOSION"     = "爆炸免疫"
        "PROTECTION_ELECTRICITY"   = "雷电免疫"
        "PROTECTION_MELEE"         = "近战免疫"
        "PROTECTION_RADIOACTIVITY" = "毒性免疫"
    }
    $perkItems = @()
    foreach ($pk in $keyPerkMap.Keys) {
        $val = $ana.perks.$pk
        if ($val -and $val -gt 0) {
            $perkItems += "$($keyPerkMap[$pk]) x$val"
        }
    }
    $totalPerkTypes = ($ana.perks.PSObject.Properties | Measure-Object).Count
    Write-Host ("重要天赋   ：（共 {0} 种）{1}" -f $totalPerkTypes, ($perkItems -join "、")) -ForegroundColor Cyan

    # Wands
    if ($ana.player.wandCount -gt 0) {
        Write-Host ("随身法杖   ：共 {0} 把" -f $ana.player.wandCount) -ForegroundColor Cyan
        $wi = 1
        foreach ($w in $ana.player.wands) {
            $spPreview = ($w.spells | Select-Object -First 8) -join ", "
            if ($w.spellCount -gt 8) { $spPreview += " ..." }
            Write-Host ("  法杖 {0}：{1}（{2} 法术）[{3}]" -f $wi, $w.name, $w.spellCount, $spPreview) -ForegroundColor Gray
            $wi++
        }
    }

    # Explored PW table
    $eastRange = if ($ana.exploredEastPWs.Count -gt 0) { "East$($ana.exploredEastPWs[0])..East$($ana.exploredEastPWs[-1]) (共$($ana.exploredEastPWs.Count)个)" } else { "无" }
    $westRange = if ($ana.exploredWestPWs.Count -gt 0) { "West$([math]::Abs($ana.exploredWestPWs[-1]))..West$([math]::Abs($ana.exploredWestPWs[0])) (共$($ana.exploredWestPWs.Count)个)" } else { "无" }
    Write-Host ("已探索范围 ：东部 = {0}  |  西部 = {1}" -f $eastRange, $westRange) -ForegroundColor Yellow

    Write-Host ""
    Write-Host ("{0,-8} {1,6} {2,8} {3,9} {4,14} {5,12} {6,10}" -f "世界", "区块", "文件数", "大小(MB)", "Cx范围", "像素场景", "圣山标记") -ForegroundColor Cyan
    Write-Host ("-" * 74) -ForegroundColor DarkGray
    foreach ($p in $ana.parallelWorlds) {
        if ($p.chunks -eq 0 -and $p.placedScenes -eq 0 -and $p.pendingScenes -eq 0) { continue }
        $cxRng = if ($p.chunks -gt 0) { "$($p.minCx)..$($p.maxCx)" } else { "-" }
        $psTxt = "$($p.placedScenes)+$($p.pendingScenes)"
        $tmTxt = "A:$($p.templeActive)/C:$($p.templeCollapsed)"
        $c = if ($p.pw -eq 0) { "Green" } elseif ($p.pw -gt 0) { "White" } else { "DarkCyan" }
        Write-Host ("{0,-8} {1,6} {2,8} {3,9:N2} {4,14} {5,12} {6,10}" -f $p.label, $p.chunks, $p.files, $p.sizeMB, $cxRng, $psTxt, $tmTxt) -ForegroundColor $c
    }
    Write-Host ""
    return $ana
}

function Show-PerkStatistics {
    param(
        [string]$TargetSaveDir = $SaveSourceDir,
        [string]$GameDir = $NoitaDir,
        [switch]$AsJson
    )

    Ensure-WorldEngine

    # Retry briefly in case Noita is mid-autosave while running
    $raw = $null
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            $raw = [NoitaWorldTool.Program]::PerksJson($TargetSaveDir, $GameDir)
            break
        } catch {
            if ($attempt -eq 3) { throw }
            Start-Sleep -Milliseconds 300
        }
    }
    $data = $raw | ConvertFrom-Json

    if ($AsJson) {
        Write-Output ($data | ConvertTo-Json -Depth 10)
        return $data
    }

    $running = [bool](Get-NoitaProcess)

    Write-Host ""
    Write-Host "========================================================================================" -ForegroundColor Cyan
    Write-Host "                              Noita 存档天赋统计（只读）" -ForegroundColor Cyan
    Write-Host "========================================================================================" -ForegroundColor Cyan
    if ($running) {
        Write-Host ("运行状态   ：Noita 运行中 — 当前展示最近一次已保存的磁盘数据（只读，不影响游戏与成就）") -ForegroundColor Yellow
    } else {
        Write-Host ("运行状态   ：Noita 未运行（只读解析，不修改任何存档文件）") -ForegroundColor Green
    }
    Write-Host ("存档时间   ：player.xml = {0}  |  world_state.xml = {1}" -f $data.playerSavedAt, $data.worldStateSavedAt) -ForegroundColor DarkGray
    if ($data.loadedFromGameFiles) {
        Write-Host ("原版词库   ：已核对原版 perk_list.lua（{0} 种）与 common.csv 中文词库 [{1}]" -f $data.catalogCount, $data.noitaDir) -ForegroundColor DarkGray
    } else {
        Write-Host ("原版词库   ：未定位到游戏安装目录，使用回退 ID 显示（可用 -NoitaDir 指定）") -ForegroundColor Yellow
    }
    Write-Host ("天赋总览   ：已获得 {0} 种  |  累计拾取 {1} 次  |  当前生效 {2} 层  |  已达上限 {3} 种  |  重复无收益 {4} 种  |  含过度叠加风险 {5} 种" -f `
        $data.uniquePerkCount, $data.totalPickups, $data.totalActiveStacks, $data.atCapCount, $data.noGainOnRepeatCount, $data.overstackRiskCount) -ForegroundColor White

    Write-Host ""
    Write-Host ("{0,-14} {1,-26} {2,4} {3,4}  {4,-26} {5}" -f "中文名称", "原版ID", "拾取", "生效", "机制叠加上限", "状态标注") -ForegroundColor Cyan
    Write-Host ("-" * 102) -ForegroundColor DarkGray

    # Sort: stackable multi-stack first, then risk, then alphabetical
    $sorted = $data.perks | Sort-Object @{E={$_.activeStacks}; Descending=$true}, @{E={$_.id}; Descending=$false}
    foreach ($p in $sorted) {
        $tags = @()
        if ($p.isAtCap)            { $tags += "[已达上限]" }
        if ($p.isNoGainOnRepeat)   { $tags += "[重复无收益]" }
        if ($p.repeatWastedCount -gt 0) { $tags += "[已浪费x$($p.repeatWastedCount)]" }
        if ($p.riskTriggered)      { $tags += "[过度叠加预警!]" }
        elseif ($p.hasOverstackRisk) { $tags += "[慎叠]" }
        if ($p.activeNote)         { $tags += "($($p.activeNote))" }
        $tagStr = $tags -join " "

        $color = if ($p.riskTriggered -or $p.repeatWastedCount -gt 0) {
            "Yellow"
        } elseif ($p.isAtCap) {
            "DarkGray"
        } elseif ($p.hasOverstackRisk) {
            "Magenta"
        } else {
            "White"
        }

        Write-Host ("{0,-14} {1,-26} {2,4} {3,4}  {4,-26} {5}" -f $p.nameZh, $p.id, $p.pickupCount, $p.activeStacks, $p.capDisplay, $tagStr) -ForegroundColor $color
    }

    # Summary sections
    $atCapList = @($data.perks | Where-Object { $_.isAtCap })
    $noGainList = @($data.perks | Where-Object { $_.isNoGainOnRepeat })
    $wastedList = @($data.perks | Where-Object { $_.repeatWastedCount -gt 0 })
    $riskList = @($data.perks | Where-Object { $_.hasOverstackRisk })

    Write-Host ""
    Write-Host "---------------------------------- 分类提示摘要 ----------------------------------" -ForegroundColor Cyan
    Write-Host ("1. 已达上限（{0} 种）：{1}" -f $atCapList.Count, (($atCapList | ForEach-Object { "$($_.nameZh)($($_.activeStacks))" }) -join "、")) -ForegroundColor DarkCyan
    Write-Host ("2. 重复获取无收益（{0} 种）：{1}" -f $noGainList.Count, (($noGainList | ForEach-Object { $_.nameZh }) -join "、")) -ForegroundColor Gray
    if ($wastedList.Count -gt 0) {
        Write-Host ("   * 注意：以下不可叠加天赋已被重复拾取：{0}" -f (($wastedList | ForEach-Object { "$($_.nameZh)(拾取$($_.pickupCount)/生效$($_.activeStacks))" }) -join "、")) -ForegroundColor Yellow
    }
    Write-Host ("3. 过度叠加可能产生负面效果（{0} 种）：" -f $riskList.Count) -ForegroundColor Magenta
    foreach ($r in $riskList) {
        $flag = if ($r.riskTriggered) { "[已达风险阈值!]" } else { "[当前安全]" }
        $thTxt = if ($null -ne $r.riskThreshold) { "建议 < $($r.riskThreshold) 层" } else { "慎叠" }
        $rc = if ($r.riskTriggered) { "Red" } else { "Yellow" }
        Write-Host ("   - {0}（当前 {1} 层，{2}）{3}：{4}" -f $r.nameZh, $r.activeStacks, $thTxt, $flag, $r.riskNote) -ForegroundColor $rc
    }
    Write-Host ""
    return $data
}

function Invoke-ReducePerk {
    param(
        [Parameter(Mandatory)][string]$TargetPerkId,
        [Parameter(Mandatory)][int]$NewStacks,
        [string]$TargetSaveDir = $SaveSourceDir,
        [string]$GameDir = $NoitaDir,
        [switch]$IsDryRun,
        [switch]$ForceRun
    )

    Ensure-WorldEngine

    if (-not $IsDryRun -and (Get-NoitaProcess)) {
        throw "安全拦截：检测到 Noita 正在运行！请先在游戏内点击「保存并退出」，待进程完全结束后再修改天赋层数。"
    }

    # 1. Dry-run preview
    $plan = [NoitaWorldTool.Program]::ReducePerkJson($TargetSaveDir, $TargetPerkId, $NewStacks, $GameDir, $true) | ConvertFrom-Json

    Write-Host ""
    Write-Host "==================== 指定天赋减层修改计划 ====================" -ForegroundColor Cyan
    Write-Host ("目标天赋   ：{0} ({1})" -f $plan.nameZh, $plan.perkId) -ForegroundColor Yellow
    Write-Host ("拾取计数   ：{0} -> {1}" -f $plan.beforePickupCount, $plan.afterPickupCount)
    Write-Host ("生效层数   ：{0} -> {1}" -f $plan.beforeActiveStacks, $plan.afterActiveStacks)
    Write-Host ("图标实体   ：{0} 个 -> 移除 {1} 个（保留 {2} 个）" -f $plan.uiEntitiesBefore, $plan.uiEntitiesRemoved, ($plan.uiEntitiesBefore - $plan.uiEntitiesRemoved))
    if ($plan.gameEffectName) {
        Write-Host ("效果实体   ：GameEffectComponent[{0}] {1} 个 -> 移除 {2} 个（保留 {3} 个）" -f $plan.gameEffectName, $plan.gameEffectEntitiesBefore, $plan.gameEffectEntitiesRemoved, ($plan.gameEffectEntitiesBefore - $plan.gameEffectEntitiesRemoved))
    }
    if ($plan.shieldEntitiesRemoved -gt 0) {
        Write-Host ("护盾实体   ：移除最外层 {0} 个并同步 PERK_SHIELD_COUNT={1}" -f $plan.shieldEntitiesRemoved, $plan.afterActiveStacks)
    }
    if ($plan.shotEffectCompsRemoved -gt 0) {
        Write-Host ("射击效果   ：移除 ShotEffectComponent {0} 个" -f $plan.shotEffectCompsRemoved)
    }
    foreach ($ac in $plan.attributeChanges) {
        Write-Host ("属性重算   ：{0}.@{1}：{2} -> {3}" -f $ac.component, $ac.attribute, $ac.before, $ac.after) -ForegroundColor Green
        Write-Host ("             公式：{0}" -f $ac.formula) -ForegroundColor DarkGray
    }
    Write-Host ("全局标志   ：{0}" -f $plan.flagAction)
    if ($plan.autosavesCleared.Count -gt 0) {
        Write-Host ("清理快照   ：{0}" -f ($plan.autosavesCleared -join ", ")) -ForegroundColor DarkGray
    }
    Write-Host ""

    if ($IsDryRun) {
        return $plan
    }

    if (-not $ForceRun) {
        $ans = Read-Host "确认创建永久备份并执行以上天赋减层修改吗？(y/N)"
        if ($ans -notin @("y", "Y", "yes", "YES")) {
            Write-Host "已取消修改。" -ForegroundColor DarkGray
            return $null
        }
    }

    Ensure-BackupRoot
    Enter-OperationLock "ReducePerk:$($plan.perkId)"
    try {
        # Capture pre-change snapshot metrics
        $beforeAna   = Get-WorldAnalysis $TargetSaveDir
        $beforePerks = [NoitaWorldTool.Program]::PerksJson($TargetSaveDir, $GameDir) | ConvertFrom-Json

        # Create permanent protected backup + update _before_restore rollback slot
        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
        $bakName = "${stamp}_pre-perk_$($plan.perkId)_$($plan.beforeActiveStacks)to$($plan.afterActiveStacks)"
        Write-Host "[1/3] 创建永久备份：$bakName" -ForegroundColor Cyan
        $preBackupDir = Invoke-SaveBackup -Type "pre-reset" -CustomFolderName $bakName -Note "天赋减层前永久备份 ($($plan.nameZh) $($plan.beforeActiveStacks)->$($plan.afterActiveStacks))" -ForceRun -ReturnPath
        if (-not $preBackupDir) { throw "备份创建失败，已中止。" }

        Write-Host "[2/3] 同步当前存档至回滚槽 (_before_restore)..." -ForegroundColor DarkCyan
        Invoke-RobocopyMirror -Source $preBackupDir -Destination $RollbackDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")

        # Apply exact reduction
        Write-Host "[3/3] 执行天赋减层修改..." -ForegroundColor Cyan
        $execRes = [NoitaWorldTool.Program]::ReducePerkJson($TargetSaveDir, $TargetPerkId, $NewStacks, $GameDir, $false) | ConvertFrom-Json

        # Post-change verification
        $afterAna   = Get-WorldAnalysis $TargetSaveDir
        $afterPerks = [NoitaWorldTool.Program]::PerksJson($TargetSaveDir, $GameDir) | ConvertFrom-Json

        Write-Host ""
        Write-Host "==================== 修改前后一致性核对 ====================" -ForegroundColor Cyan
        $checks = @(
            [PSCustomObject]@{ Name="世界种子不变"; Ok=($beforeAna.worldSeed -eq $afterAna.worldSeed); Info="$($afterAna.worldSeed)" },
            [PSCustomObject]@{ Name="TEMPLE_PERK_REROLL_COUNT 不变"; Ok=($beforeAna.globals.TEMPLE_PERK_REROLL_COUNT -eq $afterAna.globals.TEMPLE_PERK_REROLL_COUNT); Info="$($afterAna.globals.TEMPLE_PERK_REROLL_COUNT)" },
            [PSCustomObject]@{ Name="生命值与上限不变"; Ok=($beforeAna.player.hpRaw -eq $afterAna.player.hpRaw -and $beforeAna.player.maxHpRaw -eq $afterAna.player.maxHpRaw); Info="$($afterAna.player.hpDisplay)/$($afterAna.player.maxHpDisplay)" },
            [PSCustomObject]@{ Name="金币不变"; Ok=($beforeAna.player.money -eq $afterAna.player.money); Info="$($afterAna.player.money)" },
            [PSCustomObject]@{ Name="随身法杖数不变"; Ok=($beforeAna.player.wandCount -eq $afterAna.player.wandCount); Info="$($afterAna.player.wandCount) 把" },
            [PSCustomObject]@{ Name="世界区块数不变"; Ok=($beforeAna.totalChunks -eq $afterAna.totalChunks); Info="$($afterAna.totalChunks) 区块" }
        )

        # Check all other perks untouched
        $otherDiffs = @()
        $afterMap = @{}
        foreach ($ap in $afterPerks.perks) { $afterMap[$ap.id] = $ap }
        foreach ($bp in $beforePerks.perks) {
            if ($bp.id -eq $plan.perkId) { continue }
            $ap = $afterMap[$bp.id]
            if (-not $ap -or $ap.pickupCount -ne $bp.pickupCount -or $ap.activeStacks -ne $bp.activeStacks) {
                $otherDiffs += "$($bp.id)"
            }
        }
        $checks += [PSCustomObject]@{ Name="其余全部天赋完全不变"; Ok=($otherDiffs.Count -eq 0); Info=$(if ($otherDiffs.Count -eq 0) { "$($beforePerks.uniquePerkCount - 1) 种天赋无变化" } else { "异常: $($otherDiffs -join ',')" }) }

        $tAfter = $afterMap[$plan.perkId]
        $targetOk = if ($NewStacks -eq 0) { $null -eq $tAfter } else { ($null -ne $tAfter -and $tAfter.pickupCount -eq $NewStacks -and $tAfter.activeStacks -eq $NewStacks) }
        $checks += [PSCustomObject]@{ Name="目标天赋 $($plan.nameZh) 精准减层"; Ok=$targetOk; Info="$($plan.beforeActiveStacks) -> $NewStacks 层" }

        foreach ($c in $checks) {
            $tag = if ($c.Ok) { "[PASS]" } else { "[FAIL]" }
            $col = if ($c.Ok) { "Green" } else { "Red" }
            Write-Host ("{0} {1} -> {2}" -f $tag, $c.Name, $c.Info) -ForegroundColor $col
        }
        Write-Host ""
        Write-Host ("永久备份位置：{0}" -f $preBackupDir) -ForegroundColor Yellow
        Write-Host ("回滚方式    ：.\noita-save.ps1 -Action rollback  或在菜单选 [5] 撤回" ) -ForegroundColor Cyan
        return $execRes
    } finally {
        Exit-OperationLock
    }
}

function Start-InteractiveReducePerkWizard {
    Show-PerkStatistics -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir | Out-Null
    $pidIn = (Read-Host "请输入要减层的天赋原版 ID（例如 FASTER_LEVITATION，留空取消）").Trim()
    if (-not $pidIn) { return }
    $stStr = (Read-Host "请输入目标层数（非负整数，例如 1）").Trim()
    if ($stStr -notmatch '^\d+$') { Write-Host "目标层数无效。" -ForegroundColor Red; return }
    Invoke-ReducePerk -TargetPerkId $pidIn -NewStacks ([int]$stStr) | Out-Null
}

function Show-WandList([string]$TargetSaveDir = $SaveSourceDir) {
    Ensure-WorldEngine
    $data = [NoitaWorldTool.Program]::ListWandsJson($TargetSaveDir) | ConvertFrom-Json
    Write-Host ""
    Write-Host "======================== 当前随身法杖列表 ========================" -ForegroundColor Cyan
    foreach ($w in $data.wands) {
        $shuf = if ($w.shuffle) { "乱序" } else { "非乱序" }
        Write-Host ("  [{0}] {1}  ({2}, 容量 {3} 格, 法术 {4})" -f $w.index, $w.displayName, $shuf, $w.deckCapacity, $w.spellCount) -ForegroundColor Yellow
        Write-Host ("      蓝量：{0}/{1}  |  回蓝：{2}/s  |  施法延迟：{3}s ({4}f)  |  充能：{5}s ({6}f)  |  散射：{7}°  |  速度：{8}x" -f `
            $w.mana, $w.manaMax, $w.manaChargeSpeed, $w.castDelaySec, $w.castDelayFrames, $w.reloadTimeSec, $w.reloadTimeFrames, $w.spreadDegrees, $w.speedMultiplier) -ForegroundColor Gray
    }
    Write-Host ""
    return $data
}

function Invoke-UpgradeWand {
    param(
        [Parameter(Mandatory)][string]$WandSelector,
        [double]$TargetManaMax = -1,
        [double]$TargetManaCharge = -1,
        [int]$TargetCap = -1,
        [double]$TargetCastDelaySec = [double]::NaN,
        [double]$TargetReloadTimeSec = [double]::NaN,
        [string]$TargetSaveDir = $SaveSourceDir,
        [switch]$IsDryRun,
        [switch]$SkipDeploy,
        [switch]$ForceRun
    )

    Ensure-WorldEngine

    if (-not $IsDryRun -and (Get-NoitaProcess)) {
        throw "安全拦截：检测到 Noita 正在运行！请先在游戏内点击「保存并退出」，待进程完全结束后再执行法杖强化。"
    }

    # 1. Dry-run preview & vanilla reachability check
    $plan = [NoitaWorldTool.Program]::UpgradeWandJson($TargetSaveDir, $WandSelector, $TargetManaMax, $TargetManaCharge, $TargetCap, $TargetCastDelaySec, $TargetReloadTimeSec, $true, $true) | ConvertFrom-Json

    Write-Host ""
    Write-Host "====================== 指定法杖强化计划 ======================" -ForegroundColor Cyan
    Write-Host ("目标法杖   ：[{0}] {1}" -f $plan.wandIndex, $plan.before.displayName) -ForegroundColor Yellow
    Write-Host ("最大法力   ：{0} -> {1}" -f $plan.before.manaMax, $plan.after.manaMax)
    Write-Host ("法力恢复   ：{0}/s -> {1}/s" -f $plan.before.manaChargeSpeed, $plan.after.manaChargeSpeed)
    Write-Host ("容量       ：{0} 格 -> {1} 格" -f $plan.before.deckCapacity, $plan.after.deckCapacity)
    Write-Host ("施法延迟   ：{0}s ({1}f) -> {2}s ({3}f)" -f $plan.before.castDelaySec, $plan.before.castDelayFrames, $plan.after.castDelaySec, $plan.after.castDelayFrames)
    Write-Host ("充能时间   ：{0}s ({1}f) -> {2}s ({3}f)" -f $plan.before.reloadTimeSec, $plan.before.reloadTimeFrames, $plan.after.reloadTimeSec, $plan.after.reloadTimeFrames)
    Write-Host ("原样保留   ：散射={0}°, 投射物速度={1}x, 非乱序={2}, 外观={3}, 法术数={4}" -f $plan.before.spreadDegrees, $plan.before.speedMultiplier, (-not $plan.before.shuffle), $plan.before.spriteFile, $plan.before.spellCount) -ForegroundColor Green
    Write-Host "原版可达性模拟（EXTRA_MANA / EXTRA_SLOTS / FASTER_WANDS）：" -ForegroundColor Cyan
    foreach ($sn in $plan.simulationNotes) {
        Write-Host ("  - " + $sn) -ForegroundColor Gray
    }
    Write-Host ""

    if ($IsDryRun) {
        return $plan
    }

    if (-not $ForceRun) {
        $ans = Read-Host "确认创建永久备份并在 E 盘工作副本验证后部署该法杖强化吗？(y/N)"
        if ($ans -notin @("y", "Y", "yes", "YES")) {
            Write-Host "已取消强化。" -ForegroundColor DarkGray
            return $null
        }
    }

    Ensure-BackupRoot
    Enter-OperationLock "UpgradeWand:$WandSelector"
    try {
        # 2. Permanent protected backup
        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
        $tagName = Sanitize-Name ($plan.before.uiName -replace '^\$item_', '')
        if (-not $tagName) { $tagName = "wand$($plan.wandIndex)" }
        $bakName = "${stamp}_pre-wand_${tagName}"
        Write-Host "[1/4] 创建永久保护备份：$bakName" -ForegroundColor Cyan
        $preBackupDir = Invoke-SaveBackup -Type "pre-reset" -CustomFolderName $bakName -Note "法杖强化前永久备份 ($($plan.before.displayName))" -ForceRun -ReturnPath
        if (-not $preBackupDir) { throw "备份创建失败，已中止。" }

        # 3. Clone to E-drive work copy and upgrade on work copy
        $workWandDir = Join-Path $BackupRoot "_work_wand_candidate"
        Write-Host "[2/4] 创建 E 盘工作副本：$workWandDir" -ForegroundColor Cyan
        if (Test-Path $workWandDir) { Remove-Item -Path $workWandDir -Recurse -Force }
        Invoke-RobocopyMirror -Source $preBackupDir -Destination $workWandDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")

        Write-Host "[3/4] 在工作副本上执行强化..." -ForegroundColor Cyan
        $execRes = [NoitaWorldTool.Program]::UpgradeWandJson($workWandDir, $WandSelector, $TargetManaMax, $TargetManaCharge, $TargetCap, $TargetCastDelaySec, $TargetReloadTimeSec, $true, $false) | ConvertFrom-Json

        # 4. Static verification on work copy vs permanent backup
        Write-Host "[4/4] 执行工作副本静态一致性验证..." -ForegroundColor Cyan
        $wsHashB = (Get-FileHash (Join-Path $preBackupDir "world_state.xml") -Algorithm SHA256).Hash
        $wsHashA = (Get-FileHash (Join-Path $workWandDir "world_state.xml") -Algorithm SHA256).Hash
        $snHashB = (Get-FileHash (Join-Path $preBackupDir "session_numbers.salakieli") -Algorithm SHA256).Hash
        $snHashA = (Get-FileHash (Join-Path $workWandDir "session_numbers.salakieli") -Algorithm SHA256).Hash

        $anaB = Get-WorldAnalysis $preBackupDir
        $anaA = Get-WorldAnalysis $workWandDir
        $wandsB = ([NoitaWorldTool.Program]::ListWandsJson($preBackupDir) | ConvertFrom-Json).wands
        $wandsA = ([NoitaWorldTool.Program]::ListWandsJson($workWandDir) | ConvertFrom-Json).wands

        $otherWandsOk = ($wandsB.Count -eq $wandsA.Count)
        if ($otherWandsOk) {
            for ($i = 0; $i -lt $wandsB.Count; $i++) {
                if ($wandsB[$i].index -eq $plan.wandIndex) { continue }
                if (($wandsB[$i] | ConvertTo-Json -Compress) -ne ($wandsA[$i] | ConvertTo-Json -Compress)) {
                    $otherWandsOk = $false; break
                }
            }
        }
        $twA = $wandsA | Where-Object { $_.index -eq $plan.wandIndex } | Select-Object -First 1
        $preservedOk = ($twA.spreadDegrees -eq $plan.before.spreadDegrees) -and
                       ($twA.speedMultiplier -eq $plan.before.speedMultiplier) -and
                       ($twA.shuffle -eq $plan.before.shuffle) -and
                       ($twA.spriteFile -eq $plan.before.spriteFile) -and
                       ($twA.spellCount -eq $plan.before.spellCount)
        $targetOk = ($twA.manaMax -eq $plan.after.manaMax) -and
                    ($twA.manaChargeSpeed -eq $plan.after.manaChargeSpeed) -and
                    ($twA.deckCapacity -eq $plan.after.deckCapacity) -and
                    ($twA.castDelayFrames -eq $plan.after.castDelayFrames) -and
                    ($twA.reloadTimeFrames -eq $plan.after.reloadTimeFrames)

        $checks = @(
            [PSCustomObject]@{ Name="world_state.xml 逐字节不变（天赋/刷新次数/世界进度零改动）"; Ok=($wsHashB -eq $wsHashA); Info="Reroll=$($anaA.globals.TEMPLE_PERK_REROLL_COUNT)" },
            [PSCustomObject]@{ Name="session_numbers.salakieli 逐字节不变"; Ok=($snHashB -eq $snHashA); Info="Seed=$($anaA.worldSeed)" },
            [PSCustomObject]@{ Name="角色属性不变（血量/金币/坐标）"; Ok=($anaB.player.hpRaw -eq $anaA.player.hpRaw -and $anaB.player.money -eq $anaA.player.money -and $anaB.player.x -eq $anaA.player.x); Info="HP=$($anaA.player.hpDisplay), Gold=$($anaA.player.money)" },
            [PSCustomObject]@{ Name="其余随身法杖 100% 不变"; Ok=$otherWandsOk; Info="共 $($wandsA.Count - 1) 把未动" },
            [PSCustomObject]@{ Name="目标法杖原始散射/速度/外观/非乱序/法术完整保留"; Ok=$preservedOk; Info="spread=$($twA.spreadDegrees)°, spd=$($twA.speedMultiplier)x" },
            [PSCustomObject]@{ Name="目标法杖 5 项强化属性精准生效"; Ok=$targetOk; Info="$($twA.manaMax)/$($twA.manaChargeSpeed), $($twA.deckCapacity)格, $($twA.castDelaySec)s/$($twA.reloadTimeSec)s" }
        )

        $allOk = $true
        foreach ($c in $checks) {
            if (-not $c.Ok) { $allOk = $false }
            Write-Host ("{0} {1} -> {2}" -f $(if ($c.Ok) { "[PASS]" } else { "[FAIL]" }), $c.Name, $c.Info) -ForegroundColor $(if ($c.Ok) { "Green" } else { "Red" })
        }
        if (-not $allOk) {
            throw "工作副本静态验证未通过！正式存档未改动，请检查：$workWandDir"
        }

        if ($SkipDeploy) {
            Write-Host "`n已按要求跳过部署 (-NoDeploy)。验证通过的工作副本位于：$workWandDir" -ForegroundColor Yellow
            Write-Host "永久备份位置：$preBackupDir" -ForegroundColor Yellow
            return [PSCustomObject]@{ PreBackupDir=$preBackupDir; WorkDir=$workWandDir; Result=$execRes; Deployed=$false }
        }

        Write-Host "`n正在同步回滚槽 (_before_restore) 并部署候选存档到正式 save00..." -ForegroundColor Cyan
        Invoke-RobocopyMirror -Source $preBackupDir -Destination $RollbackDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")
        Invoke-RobocopyMirror -Source $workWandDir -Destination $TargetSaveDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")
        Write-Host "部署完成！正式 save00 已更新。" -ForegroundColor Green
        Write-Host "永久备份位置：$preBackupDir" -ForegroundColor Yellow
        Write-Host "一键回滚命令：.\noita-save.ps1 -Action rollback  或在菜单选 [5]" -ForegroundColor Cyan
        return [PSCustomObject]@{ PreBackupDir=$preBackupDir; WorkDir=$workWandDir; Result=$execRes; Deployed=$true }
    } finally {
        Exit-OperationLock
    }
}

function Start-InteractiveUpgradeWandWizard {
    $wl = Show-WandList $SaveSourceDir
    if ($wl.wandCount -eq 0) { Write-Host "未找到随身法杖。" -ForegroundColor Yellow; return }
    $sel = (Read-Host "请输入要强化的法杖编号或名称关键字（如 1 或 kantele，留空取消）").Trim()
    if (-not $sel) { return }
    $mMaxStr = (Read-Host "目标最大法力（留空不改，原版上限 20000）").Trim()
    $mChgStr = (Read-Host "目标法力恢复速度/s（留空不改，原版上限 20000）").Trim()
    $capStr  = (Read-Host "目标容量格数（留空不改，原版无始终施法上限 25）").Trim()
    $cdStr   = (Read-Host "目标施法延迟/秒（留空不改，如 -0.35，极限 -0.41）").Trim()
    $rlStr   = (Read-Host "目标充能时间/秒（留空不改，如 -0.35，极限 -0.41）").Trim()

    $mMax = if ($mMaxStr -ne "") { [double]$mMaxStr } else { -1 }
    $mChg = if ($mChgStr -ne "") { [double]$mChgStr } else { -1 }
    $cap  = if ($capStr  -ne "") { [int]$capStr } else { -1 }
    $cd   = if ($cdStr   -ne "") { [double]$cdStr } else { [double]::NaN }
    $rl   = if ($rlStr   -ne "") { [double]$rlStr } else { [double]::NaN }

    Invoke-UpgradeWand -WandSelector $sel -TargetManaMax $mMax -TargetManaCharge $mChg -TargetCap $cap -TargetCastDelaySec $cd -TargetReloadTimeSec $rl | Out-Null
}

# ======================== 实体定位与存档二维地图 ========================
function Invoke-FindEntities {
    param(
        [string]$Cat = "All",
        [string]$SearchQuery = "",
        [int]$MaxItems = 30,
        [int]$MapRadius = 3,
        [switch]$WithMap,
        [switch]$AsJson,
        [string]$TargetSaveDir = $SaveSourceDir,
        [string]$GameDir = $NoitaDir
    )

    Ensure-WorldEngine
    $res = [NoitaWorldTool.Program]::FindEntitiesJson($TargetSaveDir, $Cat, $SearchQuery, $GameDir, $MaxItems) | ConvertFrom-Json

    if ($AsJson) {
        Write-Output ($res | ConvertTo-Json -Depth 10)
        return $res
    }

    $running = [bool](Get-NoitaProcess)
    Write-Host ""
    Write-Host "========================================================================================" -ForegroundColor Cyan
    Write-Host "                         Noita 存档实体定位（只读解析）" -ForegroundColor Cyan
    Write-Host "========================================================================================" -ForegroundColor Cyan
    if ($running) {
        Write-Host "运行状态   ：Noita 运行中 — 磁盘数据为最近一次保存/卸载状态（活跃区块内实体可能在内存中）" -ForegroundColor Yellow
    } else {
        Write-Host "运行状态   ：Noita 未运行（磁盘存档为最新完整状态）" -ForegroundColor Green
    }
    Write-Host ("玩家坐标   ：({0}, {1})  所在世界：{2}  HP：{3:N0}  [player.xml 保存于 {4}]" -f $res.player.x, $res.player.y, $res.player.pwLabel, $res.player.hpDisplay, $res.player.savedAt) -ForegroundColor White
    Write-Host ("扫描范围   ：{0} 个实体区块文件，共解码 {1} 个实体，匹配 {2} 个（类别={3}, 关键词='{4}'）" -f $res.filesScanned, $res.totalEntitiesParsed, $res.matchedTotal, $res.category, $res.query) -ForegroundColor DarkGray

    if ($res.entities.Count -gt 0) {
        Write-Host ""
        Write-Host ("{0,-4} {1,-18} {2,-7} {3,-7} {4,15} {5,10} {6}" -f "#", "名称", "类别", "世界", "坐标 (X,Y)", "HP", "相对方向与距离") -ForegroundColor Cyan
        Write-Host ("-" * 96) -ForegroundColor DarkGray
        $i = 0
        foreach ($e in $res.entities) {
            $i++
            $hpTxt = if ($null -ne $e.hpDisplay) { "{0:N0}" -f $e.hpDisplay } else { "-" }
            $posTxt = "({0:F0},{1:F0})" -f $e.x, $e.y
            $col = switch ($e.category) { "boss" { "Red" } "wand" { "Magenta" } "item" { "Green" } default { "White" } }
            Write-Host ("{0,-4} {1,-18} {2,-7} {3,-7} {4,15} {5,10} {6}" -f $i, $e.nameZh, $e.category, $e.pwLabel, $posTxt, $hpTxt, $e.directionText) -ForegroundColor $col
        }
    } else {
        Write-Host "`n在已落盘的 entities_*.bin 中未找到匹配实体。" -ForegroundColor Yellow
    }

    if ($res.sceneHints.Count -gt 0) {
        Write-Host "`n--- 关联像素场景 / 竞技场定位 (world_pixel_scenes.bin) ---" -ForegroundColor Cyan
        foreach ($sh in $res.sceneHints) {
            Write-Host ("  [{0}] {1} -> 生成点=({2}, {3}) [{4}]  相对方向：{5}（直线 {6} px）" -f $sh.list, $sh.mat, $sh.spawnX, $sh.spawnY, $sh.pwLabel, $sh.directionText, $sh.distance) -ForegroundColor Yellow
        }
    }
    Write-Host ""

    if ($WithMap) {
        $repDir = Join-Path $ScriptDir "reports"
        if (-not (Test-Path $repDir)) { New-Item -ItemType Directory -Path $repDir -Force | Out-Null }
        $cx = [double]$res.player.x; $cy = [double]$res.player.y
        $mx = [double]::NaN; $my = [double]::NaN; $mLabel = ""
        if ($res.entities.Count -gt 0) {
            $first = $res.entities[0]
            $mx = [double]$first.x; $my = [double]$first.y; $mLabel = $first.nameZh
            $cx = ($cx + $mx) / 2.0; $cy = ($cy + $my) / 2.0
        } elseif ($res.sceneHints.Count -gt 0) {
            $sh0 = $res.sceneHints[0]
            $mx = [double]$sh0.spawnX; $my = [double]$sh0.spawnY; $mLabel = "竞技场生成点"
            $cx = ($cx + $mx) / 2.0; $cy = ($cy + $my) / 2.0
        }
        $htmlPath = Join-Path $repDir "entity_map.html"
        $pngPath  = Join-Path $repDir "entity_map.png"
        $mRes = [NoitaWorldTool.Program]::ExportMapJson($TargetSaveDir, $htmlPath, $pngPath, $cx, $cy, $MapRadius, $Cat, $SearchQuery, $GameDir, $mx, $my, $mLabel) | ConvertFrom-Json
        Write-Host ("已生成双图层交互式地图：{0}（渲染 {1} 个真实地形区块）" -f $mRes.htmlPath, $mRes.chunksRendered) -ForegroundColor Green
        Write-Host ("已生成静态标注地形图  ：{0}" -f $mRes.pngPath) -ForegroundColor Green
    }
    return $res
}

function Start-InteractiveEntitySearch {
    Write-Host ""
    Write-Host "请选择搜索类别：" -ForegroundColor Cyan
    Write-Host "  [1] Boss 搜索（全部 Boss / 小 Boss）"
    Write-Host "  [2] 地面法杖搜索"
    Write-Host "  [3] 稀有道具 / 宝箱 / 魔球 / 书籍搜索"
    Write-Host "  [4] 普通敌人搜索"
    Write-Host "  [5] 按名称或内部 ID 自由搜索（如 boss_meat / alchemist / wand）"
    $c = (Read-Host "选择").Trim()
    $cat = "All"; $q = ""
    switch ($c) {
        "1" { $cat = "Boss";  $q = (Read-Host "可选关键词过滤（留空显示全部 Boss）").Trim() }
        "2" { $cat = "Wand";  $q = (Read-Host "可选关键词过滤（留空显示全部地面法杖）").Trim() }
        "3" { $cat = "Item";  $q = (Read-Host "可选关键词过滤（留空显示全部稀有道具）").Trim() }
        "4" { $cat = "Enemy"; $q = (Read-Host "可选关键词过滤（如 wizard / meat）").Trim() }
        "5" { $cat = "All";   $q = (Read-Host "输入实体中文名、内部名或路径关键词（如 boss_meat）").Trim() }
        default { return }
    }
    $mkMap = (Read-Host "是否同时生成带实际地形与实体双图层的二维地图？(Y/n)").Trim()
    $doMap = ($mkMap -notin @("n", "N", "no", "NO"))
    Invoke-FindEntities -Cat $cat -SearchQuery $q -WithMap:$doMap | Out-Null
}

function Invoke-VerifyCandidate {
    param(
        [Parameter(Mandatory)][string]$Before,
        [Parameter(Mandatory)][string]$After,
        [int[]]$TargetPWs
    )
    Ensure-WorldEngine
    $pwCsv = ($TargetPWs -join ",")
    $raw = [NoitaWorldTool.Program]::VerifyJson($Before, $After, $pwCsv)
    $res = $raw | ConvertFrom-Json

    Write-Host ""
    Write-Host "==================== 静态一致性验证报告 ====================" -ForegroundColor Cyan
    foreach ($chk in $res.checks) {
        $mark = if ($chk.passed) { "[PASS]" } else { "[FAIL]" }
        $col  = if ($chk.passed) { "Green" } else { "Red" }
        Write-Host ("{0} {1}  ->  {2}" -f $mark, $chk.name, $chk.detail) -ForegroundColor $col
    }
    Write-Host "------------------------------------------------------------" -ForegroundColor DarkGray
    Write-Host ("文件数：{0} -> {1}（减少 {2}）" -f $res.beforeSummary.totalFiles, $res.afterSummary.totalFiles, ($res.beforeSummary.totalFiles - $res.afterSummary.totalFiles))
    Write-Host ("总大小：{0:N2} MB -> {1:N2} MB（节省 {2:N2} MB）" -f $res.beforeSummary.totalSizeMB, $res.afterSummary.totalSizeMB, [math]::Round($res.beforeSummary.totalSizeMB - $res.afterSummary.totalSizeMB, 2))
    Write-Host ("区块数：{0} -> {1}（减少 {2}）" -f $res.beforeSummary.totalChunks, $res.afterSummary.totalChunks, ($res.beforeSummary.totalChunks - $res.afterSummary.totalChunks))
    Write-Host ("像素场景(placed)：{0} -> {1}  |  pending：{2} -> {3}" -f $res.beforeSummary.pixelScenes.placed, $res.afterSummary.pixelScenes.placed, $res.beforeSummary.pixelScenes.pending, $res.afterSummary.pixelScenes.pending)
    Write-Host ("总体结论：{0}" -f $(if ($res.allPassed) { "全部通过" } else { "存在失败项，禁止部署！" })) -ForegroundColor $(if ($res.allPassed) { "Green" } else { "Red" })
    Write-Host ""
    return $res
}

function Invoke-ResetParallelWorlds {
    param(
        [string]$DirMode,
        [int]$RangeFrom = 0,
        [int]$RangeTo = 0,
        [int[]]$CustomWorlds = @(),
        [string]$ResetMode = "Full",
        [switch]$IsDryRun,
        [switch]$SkipDeploy,
        [string]$CandidateDir = $DefaultWorkDir,
        [string]$OutReport = ""
    )

    Ensure-WorldEngine

    if (-not $IsDryRun -and (Get-NoitaProcess)) {
        throw "安全拦截：检测到 Noita 正在运行！请先在游戏内点击「保存并退出」，待进程完全结束后再执行平行世界重置。"
    }

    $ana = Get-WorldAnalysis $SaveSourceDir
    $targetPWs = Resolve-TargetPWs -Analysis $ana -DirMode $DirMode -RangeFrom $RangeFrom -RangeTo $RangeTo -CustomWorlds $CustomWorlds
    if ($targetPWs.Count -eq 0) {
        Write-Host "目标范围内没有任何已探索的平行世界需要重置。" -ForegroundColor Yellow
        return $null
    }

    if ($targetPWs -contains $ana.player.pw) {
        throw ("安全拦截：玩家当前位于 {0} (PW={1}, x={2}, y={3})，正处于待重置区域！请先在游戏中返回主世界 (x ∈ [-{4}, {4})) 或其他安全区域，保存并退出后再重试。" -f $ana.player.pwLabel, $ana.player.pw, $ana.player.x, $ana.player.y, ($ana.worldWidthPixels / 2))
    }

    $pwCsv = ($targetPWs -join ",")
    $rangeTag = Format-PwRangeTag $targetPWs
    $modeLower = $ResetMode.ToLowerInvariant()

    # Step 1: Dry-run preview on live save (read-only)
    $dryRes = [NoitaWorldTool.Program]::ResetJson($SaveSourceDir, $pwCsv, $modeLower, $true) | ConvertFrom-Json

    Write-Host ""
    Write-Host "==================== 平行世界重置预删除清单 ====================" -ForegroundColor Cyan
    Write-Host ("模式       ：{0}" -f $(if ($modeLower -eq "full") { "完整重置并重新生成 (Full)" } else { "仅清理区块瘦身 (Trim)" }))
    Write-Host ("目标范围   ：{0}（PW={1}）" -f $rangeTag, $pwCsv) -ForegroundColor Yellow
    Write-Host ("玩家位置   ：{0} (x={1}, y={2}) — 安全，不在目标范围内" -f $ana.player.pwLabel, $ana.player.x, $ana.player.y) -ForegroundColor Green
    Write-Host ("保护状态   ：主世界 (PW=0)、西部世界、玩家数据、TEMPLE_PERK_REROLL_COUNT={0} 全部保留" -f $ana.globals.TEMPLE_PERK_REROLL_COUNT) -ForegroundColor Green
    Write-Host ("预计删除   ：{0} 个区块 / {1} 个文件，预计释放 {2:N2} MB" -f $dryRes.chunksDeleted, $dryRes.filesDeleted, $dryRes.estimatedFreedMB) -ForegroundColor White
    if ($modeLower -eq "full") {
        Write-Host ("像素场景   ：移除 placed={0}、pending={1}；移回 pending(spliced)={2}" -f $dryRes.pixelScenes.placedRemoved, $dryRes.pixelScenes.pendingRemoved, $dryRes.pixelScenes.placedMovedToPendingSpliced)
        Write-Host ("圣山标记   ：清理目标区域 TEMPLE_ACTIVE / TEMPLE_COLLAPSED 共 {0} 项" -f $dryRes.worldStateGlobalsRemovedCount)
    }
    Write-Host ""
    foreach ($b in $dryRes.perPwBreakdown) {
        Write-Host ("  - {0,-8}：{1,5} 区块，{2,7:N2} MB" -f $b.label, $b.chunks, $b.sizeMB) -ForegroundColor Gray
    }
    Write-Host ""

    if ($IsDryRun) {
        if ($OutReport) {
            $dryRes | ConvertTo-Json -Depth 10 | Set-Content -Path $OutReport -Encoding UTF8
            Write-Host "预删除报告已保存至：$OutReport" -ForegroundColor Cyan
        }
        return $dryRes
    }

    Ensure-BackupRoot
    Enter-OperationLock "ResetWorld:$rangeTag"
    try {
        # Step 2: Create permanent pre-reset backup & verify integrity
        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
        $backupName = "${stamp}_pre-reset_${rangeTag}"
        Write-Host "[1/4] 创建永久保留的重置前备份：$backupName" -ForegroundColor Cyan
        $preBackupDir = Invoke-SaveBackup -Type "pre-reset" -CustomFolderName $backupName -Note "重置前永久备份 ($rangeTag, Mode=$ResetMode)" -ForceRun -ReturnPath
        if (-not $preBackupDir) { throw "重置前备份创建失败，已中止。" }

        # Step 3: Clone to E-drive work copy and perform reset on work copy only
        Write-Host "[2/4] 创建 E 盘独立工作副本：$CandidateDir" -ForegroundColor Cyan
        if (Test-Path $CandidateDir) {
            Remove-Item -Path $CandidateDir -Recurse -Force
        }
        Invoke-RobocopyMirror -Source $preBackupDir -Destination $CandidateDir -ExcludeFiles @($MetaFileName, "steam_autocloud.vdf")

        Write-Host "[3/4] 在工作副本上执行 $ResetMode 重置 ($rangeTag)..." -ForegroundColor Cyan
        $swReset = [System.Diagnostics.Stopwatch]::StartNew()
        $execRes = [NoitaWorldTool.Program]::ResetJson($CandidateDir, $pwCsv, $modeLower, $false) | ConvertFrom-Json
        $swReset.Stop()
        Write-Host ("工作副本处理完成！耗时：{0:N2} 秒" -f $swReset.Elapsed.TotalSeconds) -ForegroundColor Green

        # Step 4: Static verification between permanent backup and candidate work copy
        Write-Host "[4/4] 执行静态一致性验证..." -ForegroundColor Cyan
        $verRes = Invoke-VerifyCandidate -Before $preBackupDir -After $CandidateDir -TargetPWs $targetPWs
        if (-not $verRes.allPassed) {
            throw "静态一致性验证未通过！正式存档未被修改，请检查候选副本：$CandidateDir"
        }

        # Save candidate metadata for later deploy
        $candMeta = [ordered]@{
            CreatedAt    = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
            RangeTag     = $rangeTag
            TargetPWs    = $targetPWs
            Mode         = $ResetMode
            PreBackupDir = $preBackupDir
            CandidateDir = $CandidateDir
            Verified     = $true
        }
        $candMeta | ConvertTo-Json | Set-Content -Path (Join-Path $BackupRoot "_work_candidate.meta.json") -Encoding UTF8

        if ($OutReport) {
            $bundle = [ordered]@{
                PreBackupDir = $preBackupDir
                CandidateDir = $CandidateDir
                ResetResult  = $execRes
                Verification = $verRes
            }
            $bundle | ConvertTo-Json -Depth 10 | Set-Content -Path $OutReport -Encoding UTF8
        }

        if ($SkipDeploy) {
            Write-Host "已按要求跳过自动部署 (-NoDeploy)。候选存档位于：$CandidateDir" -ForegroundColor Yellow
            Write-Host "永久重置前备份位于：$preBackupDir" -ForegroundColor Yellow
            Write-Host "确认无误后可执行：.\noita-save.ps1 -Action deploy" -ForegroundColor Cyan
            return [PSCustomObject]@{ PreBackupDir = $preBackupDir; CandidateDir = $CandidateDir; Reset = $execRes; Verification = $verRes; Deployed = $false }
        }

        if (-not $Force) {
            $depAns = Read-Host "静态验证全部通过！是否立即将候选存档部署到正式 save00？(y/N)"
            if ($depAns -notin @("y", "Y", "yes", "YES")) {
                Write-Host "已保留候选存档于 $CandidateDir，正式 save00 未改动。" -ForegroundColor Yellow
                return [PSCustomObject]@{ PreBackupDir = $preBackupDir; CandidateDir = $CandidateDir; Reset = $execRes; Verification = $verRes; Deployed = $false }
            }
        }
    } finally {
        Exit-OperationLock
    }

    # Deploy candidate using standard safe load pipeline (creates _before_restore + lock)
    Invoke-DeployCandidate -CandidateDir $CandidateDir -ForceRun:$Force -LaunchAfter:$Launch | Out-Null
    return [PSCustomObject]@{ PreBackupDir = $preBackupDir; CandidateDir = $CandidateDir; Reset = $execRes; Verification = $verRes; Deployed = $true }
}

function Invoke-DeployCandidate {
    param(
        [string]$CandidateDir = $DefaultWorkDir,
        [switch]$ForceRun,
        [switch]$LaunchAfter
    )
    if (-not (Test-Path $CandidateDir)) {
        Write-Host "未找到候选存档目录：$CandidateDir" -ForegroundColor Red
        return $false
    }
    $int = Test-BackupIntegrity $CandidateDir
    if (-not $int.Ok) {
        Write-Host "候选存档完整性校验失败：$($int.Reason)" -ForegroundColor Red
        return $false
    }
    return (Invoke-LoadBackup -TargetDir $CandidateDir -DisplayName "已验证候选存档 ($(Split-Path -Leaf $CandidateDir))" -ForceRun:$ForceRun -LaunchAfter:$LaunchAfter)
}

# ======================== 自动存档监控模式 ========================
function Start-WatchMode {
    Clear-Host
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "           Noita 自动存档监控模式（运行中）" -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "机制：每次在游戏里「保存并退出」（检测到 noita.exe 退出），自动备份一次 save00。"
    Write-Host "保留：自动存档最多保留最新 $MaxAutoBackups 份（手动档与重置前备份永不自动清理）。"
    Write-Host "保护：自动检测维护互斥锁，世界重置/读档期间自动暂停备份，避免并发冲突。"
    Write-Host "热键：[S] 立即手动存档  |  [Q] 快捷读最新档  |  [Ctrl+C] 退出监控" -ForegroundColor Yellow
    Write-Host "------------------------------------------------------------" -ForegroundColor DarkGray

    $wasRunning = [bool](Get-NoitaProcess)
    if ($wasRunning) {
        Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 检测到 Noita 正在运行，等待游戏退出后自动存档..." -ForegroundColor Green
    } else {
        Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 等待 Noita 启动..." -ForegroundColor DarkGray
    }

    while ($true) {
        $isRunning = [bool](Get-NoitaProcess)

        if (-not $wasRunning -and $isRunning) {
            Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 检测到 Noita 已启动。" -ForegroundColor Green
        } elseif ($wasRunning -and -not $isRunning) {
            Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 检测到 Noita 已退出，2 秒后自动备份..." -ForegroundColor Cyan
            Start-Sleep -Seconds 2
            if (Test-OperationLocked) {
                Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 检测到维护操作（重置/读档）正在进行，已跳过本次自动备份。" -ForegroundColor Yellow
            } elseif (-not (Get-NoitaProcess)) {
                try {
                    Invoke-SaveBackup -Note "exit" -Type "auto" -ForceRun | Out-Null
                } catch {
                    Write-Host "[$(Get-Date -Format 'HH:mm:ss')] 自动备份出错：$($_.Exception.Message)" -ForegroundColor Red
                }
            }
        }
        $wasRunning = $isRunning

        if ([Console]::KeyAvailable) {
            $key = [Console]::ReadKey($true)
            switch ($key.Key) {
                "S" {
                    Write-Host ""
                    if (Test-OperationLocked) {
                        Write-Host "维护操作进行中，请稍后再手动存档。" -ForegroundColor Yellow
                    } else {
                        $note = Read-Host "输入存档备注（留空默认）"
                        Invoke-SaveBackup -Note $note -Type "manual" | Out-Null
                    }
                }
                "Q" {
                    Write-Host ""
                    $list = Get-BackupList
                    if ($list.Count -eq 0) {
                        Write-Host "没有可读取的存档。" -ForegroundColor Yellow
                    } else {
                        $latest = $list[0]
                        Write-Host "最新存档：$($latest.Name) ($($latest.CreatedAt))" -ForegroundColor Cyan
                        Invoke-LoadBackup -TargetDir $latest.FullPath -DisplayName $latest.Name | Out-Null
                    }
                }
            }
        }

        Start-Sleep -Milliseconds 500
    }
}

# ======================== 交互式菜单 ========================
function Start-InteractiveResetWizard {
    $ana = Show-WorldAnalysis $SaveSourceDir
    Write-Host "请选择要重置的目标：" -ForegroundColor Cyan
    Write-Host "  [1] 重置全部已探索的东部平行世界"
    Write-Host "  [2] 重置全部已探索的西部平行世界"
    Write-Host "  [3] 重置全部平行世界（保留主世界）"
    Write-Host "  [4] 重置指定方向与编号范围（例如 东1-东8 或 西2-西5）"
    Write-Host "  [5] 重置指定编号列表（如 1,3,5 或 -1,-2）"
    Write-Host "  [0] 返回主菜单"
    $c = (Read-Host "选择").Trim()
    if ($c -eq "0" -or -not $c) { return }

    $dir = ""; $f = 0; $t = 0; $ws = @()
    switch ($c) {
        "1" { $dir = "East" }
        "2" { $dir = "West" }
        "3" { $dir = "All" }
        "4" {
            $dIn = (Read-Host "方向 (E=东部 / W=西部)").Trim().ToUpper()
            $dir = if ($dIn -eq "W") { "West" } else { "East" }
            $f = [int](Read-Host "起始编号（正整数，如 1）")
            $t = [int](Read-Host "结束编号（正整数，如 8）")
        }
        "5" {
            $dir = "Custom"
            $raw = Read-Host "输入平行世界编号，逗号分隔（正数=东，负数=西，如 1,2,3）"
            $ws = @($raw -split ',' | Where-Object { $_.Trim() -match '^-?\d+$' } | ForEach-Object { [int]$_.Trim() })
        }
        default { Write-Host "无效选择。" -ForegroundColor Red; return }
    }

    $mIn = (Read-Host "模式：[1] 完整重置并重新生成（推荐，默认） / [2] 仅删除区块瘦身").Trim()
    $rMode = if ($mIn -eq "2") { "Trim" } else { "Full" }

    # Always DryRun first
    Invoke-ResetParallelWorlds -DirMode $dir -RangeFrom $f -RangeTo $t -CustomWorlds $ws -ResetMode $rMode -IsDryRun | Out-Null
    $go = Read-Host "确认创建永久备份并在 E 盘工作副本执行以上重置吗？(y/N)"
    if ($go -notin @("y", "Y", "yes", "YES")) {
        Write-Host "已取消。" -ForegroundColor DarkGray
        return
    }
    Invoke-ResetParallelWorlds -DirMode $dir -RangeFrom $f -RangeTo $t -CustomWorlds $ws -ResetMode $rMode | Out-Null
}

function Show-InteractiveMenu {
    while ($true) {
        Clear-Host
        $running = [bool](Get-NoitaProcess)
        $statusText  = if ($running) { "运行中" } else { "未运行" }
        $statusColor = if ($running) { "Green" } else { "DarkGray" }
        $backups = Get-BackupList

        Write-Host "============================================================" -ForegroundColor Cyan
        Write-Host "            Noita 存档管理 & 平行世界维护工具" -ForegroundColor Cyan
        Write-Host "============================================================" -ForegroundColor Cyan
        Write-Host -NoNewline "游戏状态："
        Write-Host $statusText -ForegroundColor $statusColor
        Write-Host "存档目录：$SaveSourceDir" -ForegroundColor DarkGray
        Write-Host "备份目录：$BackupRoot（共 $($backups.Count) 份）" -ForegroundColor DarkGray
        if ($backups.Count -gt 0) {
            $latest = $backups[0]
            Write-Host "最新备份：$($latest.Name)  [$($latest.CreatedAt)]" -ForegroundColor Gray
        }
        Write-Host "------------------------------------------------------------" -ForegroundColor DarkGray
        Write-Host "  [1] 快速存档（备份当前 save00）"
        Write-Host "  [2] 读取存档（从列表选择）"
        Write-Host "  [3] 快捷读档（恢复最新一份，死后秒 SL）"
        Write-Host "  [4] 自动存档监控模式（每次退出游戏自动存档）"
        Write-Host "  [5] 撤回上次读档 / 撤销世界重置"
        Write-Host "  [6] 删除指定存档"
        Write-Host "  [7] 启动 Noita（Steam）"
        Write-Host "  [8] 打开备份文件夹"
        Write-Host "  --- 长线存档分析与平行世界维护 ---" -ForegroundColor DarkCyan
        Write-Host "  [9] 世界存档分析（种子/NG+/坐标/平行世界/刷新次数/天赋）" -ForegroundColor Cyan
        Write-Host "  [10] 重置平行世界 / 存档瘦身（自动备份 + 验证）" -ForegroundColor Cyan
        Write-Host "  [11] 部署已验证的候选存档到 save00" -ForegroundColor Cyan
        Write-Host "  [12] 天赋统计（中文名 / 拾取与生效层数 / 上限 / 过度叠加风险）" -ForegroundColor Cyan
        Write-Host "  [13] 指定天赋减层（精确消除效果与属性，自动永久备份）" -ForegroundColor Cyan
        Write-Host "  [14] 指定法杖强化（按原版天赋机制校验 + 工作副本验证）" -ForegroundColor Cyan
        Write-Host "  [15] 实体定位与存档地图（Boss/敌人/法杖/道具搜索 + 双图层地形图）" -ForegroundColor Cyan
        Write-Host "  [0] 退出"
        Write-Host "------------------------------------------------------------" -ForegroundColor DarkGray
        Write-Host ""

        $choice = (Read-Host "请选择操作编号").Trim()
        try {
            switch ($choice) {
                "1" {
                    $note = Read-Host "输入备注名（可留空，如：神圣之山3层）"
                    Invoke-SaveBackup -Note $note -Type "manual" | Out-Null
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "2" {
                    $list = Show-BackupList
                    if ($list.Count -gt 0) {
                        $idxStr = Read-Host "输入要读取的存档编号（留空取消）"
                        if ($idxStr -match '^\d+$') {
                            $idx = [int]$idxStr - 1
                            if ($idx -ge 0 -and $idx -lt $list.Count) {
                                $target = $list[$idx]
                                $ok = Invoke-LoadBackup -TargetDir $target.FullPath -DisplayName $target.Name
                                if ($ok) {
                                    $runAns = Read-Host "是否立即启动 Noita？(Y/n)"
                                    if ($runAns -notin @("n", "N", "no", "NO")) { Start-NoitaGame }
                                }
                            } else { Write-Host "编号超出范围。" -ForegroundColor Red }
                        }
                    }
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "3" {
                    $list = Get-BackupList
                    if ($list.Count -eq 0) {
                        Write-Host "没有任何可读取的备份。" -ForegroundColor Yellow
                    } else {
                        $latest = $list[0]
                        Write-Host "即将恢复最新存档：$($latest.Name) [$($latest.CreatedAt)]" -ForegroundColor Cyan
                        $ok = Invoke-LoadBackup -TargetDir $latest.FullPath -DisplayName $latest.Name
                        if ($ok) {
                            $runAns = Read-Host "是否立即启动 Noita？(Y/n)"
                            if ($runAns -notin @("n", "N", "no", "NO")) { Start-NoitaGame }
                        }
                    }
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "4" { Start-WatchMode }
                "5" {
                    Invoke-Rollback
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "6" {
                    $list = Show-BackupList
                    if ($list.Count -gt 0) {
                        $idxStr = Read-Host "输入要删除的存档编号（留空取消）"
                        if ($idxStr -match '^\d+$') {
                            $idx = [int]$idxStr - 1
                            if ($idx -ge 0 -and $idx -lt $list.Count) {
                                $target = $list[$idx]
                                if ($target.Protected) {
                                    Write-Host "警告：该备份是受保护的世界重置前永久备份！" -ForegroundColor Yellow
                                }
                                $confirm = Read-Host "确认永久删除 $($target.Name)？(y/N)"
                                if ($confirm -in @("y", "Y")) {
                                    Remove-Item -Path $target.FullPath -Recurse -Force
                                    Write-Host "已删除：$($target.Name)" -ForegroundColor Green
                                }
                            } else { Write-Host "编号超出范围。" -ForegroundColor Red }
                        }
                    }
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "7" { Start-NoitaGame; Start-Sleep -Seconds 1 }
                "8" { Ensure-BackupRoot; Start-Process explorer.exe $BackupRoot }
                "9" {
                    Show-WorldAnalysis $SaveSourceDir | Out-Null
                    Read-Host "按回车返回菜单" | Out-Null
                }
                "10" {
                    Start-InteractiveResetWizard
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "11" {
                    $ok = Invoke-DeployCandidate -CandidateDir $DefaultWorkDir
                    if ($ok) {
                        $runAns = Read-Host "是否立即启动 Noita 进行游戏内验收？(Y/n)"
                        if ($runAns -notin @("n", "N", "no", "NO")) { Start-NoitaGame }
                    }
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "12" {
                    Show-PerkStatistics -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir | Out-Null
                    Read-Host "按回车返回菜单" | Out-Null
                }
                "13" {
                    Start-InteractiveReducePerkWizard
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "14" {
                    Start-InteractiveUpgradeWandWizard
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "15" {
                    Start-InteractiveEntitySearch
                    Read-Host "`n按回车返回菜单" | Out-Null
                }
                "0" { return }
                default {
                    Write-Host "无效选项，请重新输入。" -ForegroundColor Red
                    Start-Sleep -Milliseconds 700
                }
            }
        } catch {
            Write-Host ("操作失败：" + $_.Exception.Message) -ForegroundColor Red
            Read-Host "`n按回车返回菜单" | Out-Null
        }
    }
}

# ======================== 主入口 ========================
switch ($Action) {
    "menu" { Show-InteractiveMenu }
    "save" { Invoke-SaveBackup -Note $Name -Type "manual" -ForceRun:$Force | Out-Null }
    "list" { Show-BackupList | Out-Null }
    "quickload" {
        $list = Get-BackupList
        if ($list.Count -eq 0) { Write-Host "没有任何可读取的备份。" -ForegroundColor Yellow; exit 1 }
        Invoke-LoadBackup -TargetDir $list[0].FullPath -DisplayName $list[0].Name -ForceRun:$Force -LaunchAfter:$Launch | Out-Null
    }
    "load" {
        $list = Get-BackupList
        if ($list.Count -eq 0) { Write-Host "没有任何可读取的备份。" -ForegroundColor Yellow; exit 1 }
        if (-not $Name) {
            Show-BackupList | Out-Null
            $idxStr = Read-Host "输入要读取的存档编号"
            if ($idxStr -match '^\d+$') {
                $idx = [int]$idxStr - 1
                if ($idx -ge 0 -and $idx -lt $list.Count) {
                    Invoke-LoadBackup -TargetDir $list[$idx].FullPath -DisplayName $list[$idx].Name -ForceRun:$Force -LaunchAfter:$Launch | Out-Null
                }
            }
        } else {
            $match = $list | Where-Object { $_.Name -like "*$Name*" -or $_.Note -like "*$Name*" } | Select-Object -First 1
            if (-not $match) { Write-Host "未找到匹配 '$Name' 的存档。" -ForegroundColor Red; exit 1 }
            Invoke-LoadBackup -TargetDir $match.FullPath -DisplayName $match.Name -ForceRun:$Force -LaunchAfter:$Launch | Out-Null
        }
    }
    "rollback" { Invoke-Rollback -ForceRun:$Force -LaunchAfter:$Launch }
    "watch"    { Start-WatchMode }
    "delete" {
        $list = Get-BackupList
        if (-not $Name) { Write-Host "请通过 -Name 指定要删除的存档名称。" -ForegroundColor Yellow; exit 1 }
        $match = $list | Where-Object { $_.Name -eq $Name } | Select-Object -First 1
        if (-not $match) { Write-Host "未找到存档：$Name" -ForegroundColor Red; exit 1 }
        Remove-Item -Path $match.FullPath -Recurse -Force
        Write-Host "已删除：$($match.Name)" -ForegroundColor Green
    }
    "analyze" {
        Show-WorldAnalysis -TargetSaveDir $SaveSourceDir -AsJson:$Json | Out-Null
    }
    "perks" {
        Show-PerkStatistics -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir -AsJson:$Json | Out-Null
    }
    "reduceperk" {
        if (-not $PerkId -or $TargetStacks -lt 0) {
            Start-InteractiveReducePerkWizard
        } else {
            Invoke-ReducePerk -TargetPerkId $PerkId -NewStacks $TargetStacks -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir -IsDryRun:$DryRun -ForceRun:$Force | Out-Null
        }
    }
    "upgradewand" {
        if (-not $Wand) {
            Start-InteractiveUpgradeWandWizard
        } else {
            Invoke-UpgradeWand -WandSelector $Wand -TargetManaMax $ManaMax -TargetManaCharge $ManaCharge -TargetCap $Capacity -TargetCastDelaySec $CastDelay -TargetReloadTimeSec $ReloadTime -TargetSaveDir $SaveSourceDir -IsDryRun:$DryRun -SkipDeploy:$NoDeploy -ForceRun:$Force | Out-Null
        }
    }
    "findentity" {
        if ($Category -eq "All" -and -not $Query -and -not $Json) {
            Start-InteractiveEntitySearch
        } else {
            Invoke-FindEntities -Cat $Category -SearchQuery $Query -MaxItems $Limit -MapRadius $Radius -WithMap:$ExportMap -AsJson:$Json -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir | Out-Null
        }
    }
    "map" {
        Invoke-FindEntities -Cat $Category -SearchQuery $Query -MaxItems $Limit -MapRadius $Radius -WithMap -TargetSaveDir $SaveSourceDir -GameDir $NoitaDir | Out-Null
    }
    "resetworld" {
        if (-not $Direction -and $Worlds.Count -eq 0) {
            Start-InteractiveResetWizard
        } else {
            Invoke-ResetParallelWorlds -DirMode $Direction -RangeFrom $From -RangeTo $To -CustomWorlds $Worlds -ResetMode $Mode -IsDryRun:$DryRun -SkipDeploy:$NoDeploy -CandidateDir $DefaultWorkDir -OutReport $ReportPath | Out-Null
        }
    }
    "verify" {
        $bDir = $BeforeDir
        $aDir = if ($AfterDir) { $AfterDir } else { $DefaultWorkDir }
        $metaFile = Join-Path $BackupRoot "_work_candidate.meta.json"
        $pws = @()
        if ((Test-Path $metaFile) -and (-not $bDir)) {
            $m = Get-Content $metaFile -Raw -Encoding UTF8 | ConvertFrom-Json
            $bDir = $m.PreBackupDir
            $aDir = $m.CandidateDir
            $pws  = @($m.TargetPWs)
        }
        if (-not $bDir) { throw "请通过 -BeforeDir 指定修改前的备份目录。" }
        if ($pws.Count -eq 0) {
            $anaB = Get-WorldAnalysis $bDir
            $pws = Resolve-TargetPWs -Analysis $anaB -DirMode $(if ($Direction) { $Direction } else { "East" }) -RangeFrom $From -RangeTo $To -CustomWorlds $Worlds
        }
        $v = Invoke-VerifyCandidate -Before $bDir -After $aDir -TargetPWs $pws
        if (-not $v.allPassed) { exit 1 }
    }
    "deploy" {
        $ok = Invoke-DeployCandidate -CandidateDir $DefaultWorkDir -ForceRun:$Force -LaunchAfter:$Launch
        if (-not $ok) { exit 1 }
    }
}
