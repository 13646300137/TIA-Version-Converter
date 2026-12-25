<#
  TIA 版本转换（独立版）—— 一键构建

  产物：
    dist\TIA版本转换.exe     主程序（WinForms 单文件，内嵌转换内核与各版本宿主）
    dist\TIA环境检查.exe     环境自检（控制台程序，拷到现场直接双击）
    dist\tiaconv.exe         命令行内核（调试 / 脚本调用）

  用法：
    pwsh -File build.ps1                 全量构建并发布到桌面
    pwsh -File build.ps1 -Out D:\发布     指定发布目录
    pwsh -File build.ps1 -SkipHosts      复用 src\host 里已编好的宿主（省 1~2 分钟）
    pwsh -File build.ps1 -NoPublish      只产出到 dist，不往发布目录拷
#>
[CmdletBinding()]
param(
    [string]$Out = '',
    [switch]$SkipHosts,
    [switch]$NoPublish
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $Out) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    if (-not $desktop) { $desktop = $root }
    $Out = Join-Path $desktop 'TIA版本转换'
}
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# ── 版本：VERSION 是唯一来源，同时写进 exe 属性 ─────────────────────────────
$ver = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw -Encoding UTF8).Trim()
$parts = @($ver.Split('.'))
while ($parts.Count -lt 4) { $parts += '0' }
$ver4 = ($parts[0..3] -join '.')

# ── Go：优先 PATH，其次 GOROOT 与系统默认安装位置 ───────────────────────────
$goExe = $null
$cmd = Get-Command go -ErrorAction SilentlyContinue
if ($cmd) { $goExe = $cmd.Source }
if (-not $goExe -and $env:GOROOT) {
    $p = Join-Path $env:GOROOT 'bin\go.exe'
    if (Test-Path -LiteralPath $p) { $goExe = $p }
}
if (-not $goExe) {
    foreach ($p in @(
        'C:\Go\bin\go.exe',
        (Join-Path $env:LOCALAPPDATA 'Programs\Go\bin\go.exe')
    )) {
        if ($p -and (Test-Path -LiteralPath $p)) { $goExe = $p; break }
    }
}
if (-not $goExe) { throw '没有找到 Go（1.26+）。请把 go.exe 放进 PATH，或设置 GOROOT 环境变量。' }

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "未找到 csc.exe：$csc" }

Write-Host ("TIA 版本转换 构建 v{0}" -f $ver)
Write-Host ("  Go   : {0}" -f $goExe)
Write-Host ("  发布 : {0}" -f $(if ($NoPublish) { '（本次不发布）' } else { $Out }))

# ── 1. 导出宿主 / 工程构建器：按本机每个 Openness 版本各编一份 ──────────────
if (-not $SkipHosts) {
    Write-Host ''
    Write-Host '[1/3] 编译导出宿主与工程构建器'
    & pwsh -NoProfile -File (Join-Path $root 'src\host\build-hosts.ps1')
    if ($LASTEXITCODE -ne 0) { throw "宿主编译失败：$LASTEXITCODE" }
} else {
    Write-Host ''
    Write-Host '[1/3] 跳过宿主编译（-SkipHosts）'
}

$tools = @(
    'TIAVersionHost.exe', 'TIAProjectBuilder.exe',
    'TIAVersionHost151.exe', 'TIAProjectBuilder151.exe',
    'TIAVersionHost16.exe', 'TIAProjectBuilder16.exe',
    'TIAVersionHost17.exe', 'TIAProjectBuilder17.exe',
    'TIAVersionHost18.exe', 'TIAProjectBuilder18.exe',
    'TIAVersionHost19.exe', 'TIAProjectBuilder19.exe',
    'TIAVersionHost20.exe', 'TIAProjectBuilder20.exe',
    'TIAVersionHost21.exe', 'TIAProjectBuilder21.exe',
    'TIAVersionHost211.exe', 'TIAProjectBuilder211.exe',
    'TiaGuiFix.exe'
)
foreach ($f in $tools) {
    $p = Join-Path $root "src\host\$f"
    if (-not (Test-Path -LiteralPath $p)) { throw "缺少组件：src\host\$f（先跑一次不带 -SkipHosts 的构建）" }
}

# ── 2. 转换内核 + 环境检查（纯 Go，无平台依赖）──────────────────────────────
Write-Host ''
Write-Host '[2/3] 编译转换内核与环境检查'
Push-Location (Join-Path $root 'src\core')
try {
    $oldGoFlags = $env:GOFLAGS
    $env:GOFLAGS = '-mod=mod'
    & $goExe build -trimpath -ldflags '-s -w' -o (Join-Path $dist 'tiaconv.exe') .\cmd\tiaconv
    if ($LASTEXITCODE -ne 0) { throw "tiaconv 编译失败：$LASTEXITCODE" }
    & $goExe build -trimpath -ldflags '-s -w' -o (Join-Path $dist 'TIA环境检查.exe') .\cmd\tiaenv
    if ($LASTEXITCODE -ne 0) { throw "TIA环境检查 编译失败：$LASTEXITCODE" }
} finally {
    $env:GOFLAGS = $oldGoFlags
    Pop-Location
}
Write-Host ("  tiaconv.exe      {0:N0} KB" -f ((Get-Item -LiteralPath (Join-Path $dist 'tiaconv.exe')).Length / 1KB))
Write-Host ("  TIA环境检查.exe  {0:N0} KB" -f ((Get-Item -LiteralPath (Join-Path $dist 'TIA环境检查.exe')).Length / 1KB))

# ── 3. 主程序：内核 + 宿主全部嵌进单个 exe ──────────────────────────────────
Write-Host ''
Write-Host '[3/3] 编译主程序'
$buildDir = Join-Path $root 'build'
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
$verInfo = Join-Path $buildDir 'VersionInfo.cs'
@"
// 由 build.ps1 按 VERSION 生成，不要手改
using System.Reflection;
[assembly: AssemblyVersion("$ver4")]
[assembly: AssemblyFileVersion("$ver4")]
"@ | Set-Content -LiteralPath $verInfo -Encoding UTF8

$resArgs = @("/resource:$(Join-Path $dist 'tiaconv.exe'),tiaconv.exe")
foreach ($f in $tools) {
    $resArgs += "/resource:$(Join-Path $root "src\host\$f"),$f"
}

$exe = Join-Path $dist 'TIA版本转换.exe'
$gui = Join-Path $root 'src\gui'
$cscArgs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001',
    "/win32icon:$(Join-Path $gui 'app.ico')",
    '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll'
) + $resArgs + @(
    "/out:$exe",
    (Join-Path $gui 'MainForm.cs'),
    (Join-Path $gui 'OpennessSetup.cs'),
    (Join-Path $gui 'OpennessGuard.cs'),
    (Join-Path $gui 'AssemblyInfo.cs'),
    $verInfo
)
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "主程序编译失败：$LASTEXITCODE" }
Write-Host ("  TIA版本转换.exe  {0:N0} KB" -f ((Get-Item -LiteralPath $exe).Length / 1KB))

# ── 4. 发布：只往目标目录放这两个 exe，宿主/内核都在主程序里 ────────────────
if (-not $NoPublish) {
    New-Item -ItemType Directory -Force -Path $Out | Out-Null
    foreach ($name in 'TIA版本转换.exe', 'TIA环境检查.exe') {
        $target = Join-Path $Out $name
        try {
            Copy-Item -LiteralPath (Join-Path $dist $name) -Destination $target -Force
        } catch {
            throw ("发布失败：{0} 可能正在运行，先关掉再构建。{1}" -f $name, $_.Exception.Message)
        }
    }
    Write-Host ''
    Write-Host ("已发布到 {0}" -f $Out)
}

# ── 5. 构建后自检：内核能报版本、能识别本机博途 ─────────────────────────────
Write-Host ''
Write-Host '自检'
& (Join-Path $dist 'tiaconv.exe') version
if ($LASTEXITCODE -ne 0) { throw "tiaconv 自检失败：$LASTEXITCODE" }
