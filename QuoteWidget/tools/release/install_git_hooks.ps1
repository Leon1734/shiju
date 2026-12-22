# 安装仓库级 pre-commit 钩子：阻止疑似 API Key（智谱格式 32位hex.16位 / sk- 令牌）进入提交。
# 用法: powershell -File install_git_hooks.ps1     （每个克隆装一次；.git/hooks 不入库）
# 背景：v2.4.2 打包注入 Key 后未还原，真实 Key 随提交进入公开仓库。

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))   # tools/release -> 项目根 -> 仓库根
$hooksDir = (git -C $repoRoot rev-parse --git-path hooks).Trim()
if (-not [System.IO.Path]::IsPathRooted($hooksDir)) { $hooksDir = Join-Path $repoRoot $hooksDir }
$hookPath = Join-Path $hooksDir "pre-commit"

# 钩子内容保持纯 ASCII 且 LF 换行（CRLF 会让 shebang 失效）；测试目录排除（测试夹具可用假 Key）
$hook = @'
#!/bin/sh
# shiju pre-commit guard: block commits carrying API-key-like secrets.
pattern='[0-9a-f]{32}\.[A-Za-z0-9]{16}|sk-[A-Za-z0-9]{20,}'
hits=$(git diff --cached -U0 --no-color -- . ':(exclude)tools/Tests/*' | grep -E '^\+' | grep -vE '^\+\+\+' | grep -E "$pattern" | head -3)
if [ -n "$hits" ]; then
  echo "pre-commit: staged content looks like it contains an API key - commit blocked." >&2
  echo "pre-commit: source must keep the placeholder; real keys are injected only at packaging." >&2
  echo "$hits" | sed -E "s/$pattern/<KEY>/g" >&2
  exit 1
fi
exit 0
'@

New-Item -ItemType Directory -Force -Path $hooksDir | Out-Null
[System.IO.File]::WriteAllText($hookPath, $hook.Replace("`r`n", "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
Write-Host "pre-commit hook installed: $hookPath"
