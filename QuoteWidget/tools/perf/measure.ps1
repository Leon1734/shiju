# 拾句 · 轻量化测量脚本
# 用法: powershell -File measure.ps1 [-ExeDir <目录>] [-Card] [-ProfileFrom <settings.json>] [-IdleSeconds 20] [-Runs 1] [-Label before]
# 测量: 启动到"首句就绪"耗时（读日志埋点 startup:）、空闲 CPU、工作集/私有内存。
# 用独立的临时数据目录（--data-dir），不触碰 %APPDATA%\QuoteWidget 的真实配置。
# 默认用合成的空闲配置（全透明或 -Card 纯色卡片，关自动换句和一言）——测的是"纯空闲下限"；
# -ProfileFrom 整份复制一份真实 settings.json 进临时目录——测的是用户实际配置下的表现（流光、打字机、换句、一言都照常跑）。
# 若已有 QuoteWidget.exe 在运行则拒绝测量（单实例互斥会让新实例直接退出，也不去打扰正在运行的实例）。

param(
    [string]$ExeDir = "",
    [switch]$Card,
    [string]$ProfileFrom = "",
    [int]$IdleSeconds = 20,
    [int]$Runs = 1,
    [string]$Label = "",
    [switch]$KeepProfile
)

$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)   # tools/perf -> 项目根
if (-not $ExeDir) { $ExeDir = Join-Path $projectDir "bin\Release\net10.0-windows\win-x64" }
$exe = Join-Path $ExeDir "QuoteWidget.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "找不到 $exe" }
if (Get-Process QuoteWidget -ErrorAction SilentlyContinue) {
    throw "已有拾句在运行：请先从托盘退出后再测量（脚本不会主动结束正在运行的实例）"
}

$utf8 = New-Object System.Text.UTF8Encoding($false)
$results = @()

for ($run = 1; $run -le $Runs; $run++) {
    # —— 独立临时配置：默认关闭自动换句与一言，保证"空闲"就是纯空闲 ——
    $profileDir = Join-Path $env:TEMP ("shiju-perf-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $profileDir | Out-Null
    if ($ProfileFrom) {
        # 按真实配置测：整份复制（原文件不动），只关掉更新检查，免得一次性的网络请求混进采样
        $settings = [System.IO.File]::ReadAllText($ProfileFrom, [System.Text.Encoding]::UTF8)
        $settings = $settings -replace '("GitHubUpdateCheck"\s*:\s*)true', '${1}false'
    } else {
        $bg = if ($Card) { "Solid" } else { "Transparent" }
        $settings = '{"BgMode":"' + $bg + '","OnboardingShown":true,"UseHitokoto":false,"AutoSwitch":false,"GitHubUpdateCheck":false}'
    }
    [System.IO.File]::WriteAllText((Join-Path $profileDir "settings.json"), $settings, $utf8)

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = '--data-dir="' + $profileDir + '"'
    $psi.WorkingDirectory = $ExeDir
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)

    try {
        # —— 启动到首句就绪（读日志埋点） ——
        $logDir = Join-Path $profileDir "logs"
        $deadline = (Get-Date).AddSeconds(30)
        $watch = [System.Diagnostics.Stopwatch]::StartNew()
        $text = $null
        while ((Get-Date) -lt $deadline) {
            if ($p.HasExited) { throw "程序启动后即退出，退出码 $($p.ExitCode)" }
            $log = Get-ChildItem $logDir -Filter "app-*.log" -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($log) {
                $text = [System.IO.File]::ReadAllText($log.FullName, [System.Text.Encoding]::UTF8)
                if ($text -match "startup: 首句就绪") { break }
            }
            Start-Sleep -Milliseconds 100
        }
        if (-not ($text -match "startup: 首句就绪")) {
            $tail = if ($text) { ($text -split "`n" | Select-Object -Last 5) -join " / " } else { "(没有日志)" }
            throw "30 秒内没有等到首句就绪。日志目录 $logDir ；末尾：$tail"
        }
        $wallMs = $watch.ElapsedMilliseconds
        $stages = @{}
        foreach ($m in [regex]::Matches($text, "startup: (\S+) (\d+)ms")) {
            $stages[$m.Groups[1].Value] = [int]$m.Groups[2].Value
        }
        $firstMs = $stages["首句就绪"]

        # —— 等首句动画结束后取内存 ——
        Start-Sleep -Seconds 4
        $p.Refresh()
        $ws = $p.WorkingSet64 / 1MB
        $private = $p.PrivateMemorySize64 / 1MB
        $threads = $p.Threads.Count
        $handles = $p.HandleCount

        # —— 空闲 CPU：两次采样间进程消耗的 CPU 时间 ——
        $cpu0 = $p.TotalProcessorTime
        Start-Sleep -Seconds $IdleSeconds
        $p.Refresh()
        $cpuSeconds = ($p.TotalProcessorTime - $cpu0).TotalSeconds
        $cpuPct = $cpuSeconds / $IdleSeconds * 100
        $wsIdle = $p.WorkingSet64 / 1MB

        $results += [pscustomobject]@{
            Run = $run; FirstMs = $firstMs; WallMs = $wallMs; Stages = $stages
            WorkingSetMB = [math]::Round($ws, 1); PrivateMB = [math]::Round($private, 1)
            WorkingSetIdleMB = [math]::Round($wsIdle, 1); Threads = $threads; Handles = $handles
            CpuSeconds = [math]::Round($cpuSeconds, 3); CpuOneCorePct = [math]::Round($cpuPct, 2)
        }
    }
    finally {
        # 只关闭本脚本启动的这个进程
        if (-not $p.HasExited) {
            $null = $p.CloseMainWindow()
            if (-not $p.WaitForExit(3000)) { $p.Kill(); $p.WaitForExit(3000) }
        }
        $p.Dispose()
        if ($KeepProfile) { Write-Host "临时配置已保留: $profileDir" }
        else { Remove-Item -LiteralPath $profileDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

$mode = if ($ProfileFrom) { "真实配置（复制自 $ProfileFrom）" } elseif ($Card) { "卡片模式(流光渐变)" } else { "全透明模式" }
Write-Host "=== 拾句轻量化测量 [$Label] $mode · $Runs 次 · 空闲采样 ${IdleSeconds}s ==="
foreach ($r in $results) {
    $stageText = ($r.Stages.GetEnumerator() | Sort-Object Value | ForEach-Object { "$($_.Key) $($_.Value)ms" }) -join " | "
    Write-Host ("第 {0} 次: 启动 {1}（墙钟 {2}ms）" -f $r.Run, $stageText, $r.WallMs)
    Write-Host ("         内存: 工作集 {0} MB / 私有 {1} MB（空闲后工作集 {2} MB）· 线程 {3} · 句柄 {4}" -f `
        $r.WorkingSetMB, $r.PrivateMB, $r.WorkingSetIdleMB, $r.Threads, $r.Handles)
    Write-Host ("         空闲 CPU: {0}s（单核 {1}%）" -f $r.CpuSeconds, $r.CpuOneCorePct)
}
$avgFirst = [math]::Round(($results | Measure-Object FirstMs -Average).Average)
$avgWs = [math]::Round(($results | Measure-Object WorkingSetMB -Average).Average, 1)
$avgPrivate = [math]::Round(($results | Measure-Object PrivateMB -Average).Average, 1)
$avgCpu = [math]::Round(($results | Measure-Object CpuOneCorePct -Average).Average, 2)
Write-Host ("汇总: 首句就绪 {0}ms · 工作集 {1} MB · 私有 {2} MB · 空闲单核 {3}%" -f $avgFirst, $avgWs, $avgPrivate, $avgCpu)
Write-Host ("JSON: " + (@{ label = $Label; mode = $mode; runs = $Runs; firstMs = $avgFirst; workingSetMB = $avgWs; privateMB = $avgPrivate; idleCpuOneCorePct = $avgCpu } | ConvertTo-Json -Compress))
