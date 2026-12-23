# 拾句 · 便携版打包脚本
# 用法: powershell -File make_portable.ps1 [-Version "3.0.0"] [-Public]
#   默认（个人版）：把 tools/release/zhipu.key 注入源码 → publish → 还原占位符，
#                   产物 release\拾句_v版本_便携版.zip（含预配置 Key，只在本机，绝不入库、不传公开仓库）
#   -Public（公开版）：不注入 Key，产物 release\拾句_v版本_公开版.zip（用户自行填写 Key，可上传 GitHub Release）
# 两版都含 exe + 词库 + 词典 + 使用说明

param(
    [string]$Version = "3.0.0",
    [switch]$Public
)

$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)   # tools/release -> 项目根
$releaseDir = Join-Path $projectDir "release"

# 注入 Key（Key 只进产物，不进源码；用 .NET IO 避免 PS5.1 的 ANSI 误读）
$keyFile = Join-Path $PSScriptRoot "zhipu.key"
$settingsCs = Join-Path $projectDir "Models\AppSettings.cs"
$placeholder = "在这里填入你的智谱APIKey"
$key = ""
$injected = $false
if (-not $Public -and (Test-Path -LiteralPath $keyFile)) {
    $key = [System.IO.File]::ReadAllText($keyFile).Trim()
    $src = [System.IO.File]::ReadAllText($settingsCs)
    if ($key -and $src.Contains($placeholder)) {
        [System.IO.File]::WriteAllText($settingsCs, $src.Replace($placeholder, $key))
        $injected = $true
        Write-Host "已注入智谱 Key（发布后自动还原占位符）"
    }
    elseif ($key) {
        throw "源码里找不到占位符「$placeholder」，拒绝打包：请先确认 Models\AppSettings.cs 的 Key 默认值是占位符（真实 Key 不得进入源码）"
    }
}
if ($Public) { Write-Host "公开版：不注入 Key" }

try {
    Write-Host "[1/3] dotnet publish (单文件 Release)..."
    Push-Location $projectDir
    dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -nologo -v q
    if ($LASTEXITCODE -ne 0) { Pop-Location; throw "publish 失败" }
    Pop-Location
}
finally {
    # 还原源码占位符（即使 publish 失败也要还原，Key 只进产物，不进源码）
    if ($injected) {
        $src = [System.IO.File]::ReadAllText($settingsCs)
        [System.IO.File]::WriteAllText($settingsCs, $src.Replace($key, $placeholder))
        Write-Host "源码占位符已还原"
    }
}

$publishDir = Join-Path $projectDir "bin\Release\net10.0-windows\win-x64\publish"
$winDir = Join-Path $projectDir "bin\Release\net10.0-windows\win-x64"
$stageDir = Join-Path $releaseDir "stage"
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir | Out-Null

Write-Host "[2/3] 组装便携包..."
Copy-Item (Join-Path $publishDir "QuoteWidget.exe") $stageDir

# 词库与词典（内置四类 + 扩展包 + 离线词典）随包分发；「我的拾句」是本机的私人拾取内容，不随包分发
foreach ($name in @("词库", "词典")) {
    $src = Join-Path $winDir $name
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir $name) -Recurse -Force
    }
}
Remove-Item -LiteralPath (Join-Path $stageDir "词库\我的拾句.md") -ErrorAction SilentlyContinue

$translateNote = if ($Public) {
@"

翻译默认使用智谱 GLM-4-Flash（免费引擎）：请先在 设置 -> 翻译引擎 里填写你自己的 API Key
（注册 open.bigmodel.cn 获取）；也可以切换到完全离线的「离线词典」引擎。
"@
} else {
@"

翻译已预配置智谱 GLM-4-Flash（免费引擎），开箱即用；
如需更换引擎，在 设置 -> 翻译引擎 里选择并填写对应的 API Key。
"@
}

$readme = @"
拾句 · 桌面名言挂件 v$Version
================================

使用：双击 QuoteWidget.exe 即用（需已安装 .NET 10 桌面运行时）。挂件没有标题栏：
拖动 = 移动   ·   悬停 = 操作按钮   ·   滚轮 = 换句   ·   右键 = 功能菜单   ·   托盘图标 = 全部功能

本包已内置：
  词库\        全部词库（内置四类 + 扩展包，可编辑增补，也可放自己的 .md/.txt）
  词典\        离线查词词典（可自行扩充词条）
$translateNote

v3 新增：
  朗读        Windows 内置语音朗读当前句（悬停按钮 / 右键 / 快捷键 Ctrl+Alt+S）
  最近遇见    自动记下展示过的每一句（含一言在线句），可按关键词找回；「找一句」可搜整个词库
  拾取        在任意应用里复制一句话，按 Ctrl+Alt+J 收进「我的拾句」词库（出处取自当前窗口标题），
              也可以把文字直接拖到挂件上
  收藏编辑    收藏夹里可编辑正文 / 出处 / 标签，并添加备注

数据保存在 %APPDATA%\QuoteWidget\（设置/收藏/遇见历史/日志），删除不影响程序。

退出：托盘图标右键 -> 退出（或运行 QuoteWidget.exe --exit）。
"@
Set-Content -Path (Join-Path $stageDir "使用说明.txt") -Value $readme -Encoding UTF8

Write-Host "[3/3] 压缩..."
$variant = if ($Public) { "公开版" } else { "便携版" }
$zipPath = Join-Path $releaseDir "拾句_v$Version`_$variant.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath
Remove-Item $stageDir -Recurse -Force

$size = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1KB)
Write-Host "完成: $zipPath ($size KB)"
