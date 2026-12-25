# 编译导出宿主与工程构建器（按本机装着的每个 Openness 版本各出一份）
# 用法：pwsh -File tools\tia-host\build-hosts.ps1
#
# 为什么要每个版本一份：宿主是引用某个版本的 Siemens.Engineering 编出来的，
# V21 起这个程序集还拆成了 Siemens.Engineering.Base.dll。用错版本的宿主在别的电脑上
# 会在加载程序集时直接失败（表现就是“转换失败”“什么都转不出来”）。
# 输出：
#   TIAVersionHost15.exe / ...18.exe / ...21.exe / ...211.exe   导出宿主
#   TIAProjectBuilder15.exe / ...18.exe / ...21.exe / ...211.exe 工程构建器
#   TIAVersionHost.exe / TIAProjectBuilder.exe                  最高版本那份的副本，做兜底
$ErrorActionPreference = 'Stop'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$src = $PSScriptRoot

# 从 ...\Portal V18\PublicAPI\V15.1\net48 这类路径里取出最后一个版本段（API 版本，不是父目录 Portal 版本）
function VerLabel([string]$dir) {
  $segs = $dir.Split('\')
  for ($i = $segs.Count - 1; $i -ge 0; $i--) {
    if ($segs[$i] -match '^[Vv](\d+(\.\d+)?)$') { return $Matches[1] }
  }
  return ''
}
# 只收转换工具支持、且有对应构建器源码的 API 版本（跳过 V15 旧版和 *.AddIn 目录）
$supported = @('15.1', '16', '17', '18', '19', '20', '21', '21.1')

# 收集本机所有可编译的 Openness 目录。
# 新版 Portal 的 PublicAPI 下会附带旧版本兼容目录（如 Portal V19\PublicAPI\V17），
# 它们的 DLL 实际是 V19 的，不能顶替真正的 Portal V17 目录；所以先收「Portal 版本 == API 版本」的精确目录，再收其余兼容目录兜底。
$exact = @{}
$fallback = @{}
foreach ($drive in 'C', 'D', 'E', 'F') {
  foreach ($base in 'Program Files', 'Program Files (x86)') {
    $root = "$drive`:\$base\Siemens\Automation"
    if (-not (Test-Path $root)) { continue }
    foreach ($portal in Get-ChildItem $root -Directory -Filter 'Portal V*') {
      $portalVer = $portal.Name -replace '^Portal\s+[Vv]', ''
      $pub = Join-Path $portal.FullName 'PublicAPI'
      if (-not (Test-Path $pub)) { continue }
      foreach ($v in Get-ChildItem $pub -Directory) {
        foreach ($d in @($v.FullName, (Join-Path $v.FullName 'net48'))) {
          $hasBase = Test-Path (Join-Path $d 'Siemens.Engineering.Base.dll')
          $hasDll = Test-Path (Join-Path $d 'Siemens.Engineering.dll')
          if (-not ($hasBase -or $hasDll)) { continue }
          $lbl = VerLabel $d
          if ($lbl -eq '' -or ($supported -notcontains $lbl)) { continue }
          if ($portalVer -eq $lbl) {
            if (-not $exact.ContainsKey($lbl)) { $exact[$lbl] = $d }
          } else {
            if (-not $fallback.ContainsKey($lbl)) { $fallback[$lbl] = $d }
          }
        }
      }
    }
  }
}
$apis = @{}
foreach ($k in $exact.Keys) { $apis[$k] = $exact[$k] }
foreach ($k in $fallback.Keys) { if (-not $apis.ContainsKey($k)) { $apis[$k] = $fallback[$k] } }
if ($apis.Count -eq 0) { throw "本机没有找到 TIA Portal Openness" }

function Get-Refs([string]$dir) {
  if (Test-Path (Join-Path $dir 'Siemens.Engineering.Base.dll')) {
    $r = @('/r:' + (Join-Path $dir 'Siemens.Engineering.Base.dll'))
    $s = Join-Path $dir 'Siemens.Engineering.Step7.dll'
    if (Test-Path $s) { $r += ('/r:' + $s) }
    return $r
  }
  return @('/r:' + (Join-Path $dir 'Siemens.Engineering.dll'))
}

function Build-Exe {
  param([string]$Out, [string[]]$Refs, [string]$Source, [int]$Compat)
  $code = $Source
  if ($Compat -gt 0) {
    $tmp = Join-Path $env:TEMP ("src_${Compat}_" + (Split-Path $Source -Leaf))
    (Get-Content $Source -Raw -Encoding UTF8) `
      -replace 'private const int CompatMajor = 0;', ("private const int CompatMajor = $Compat;") |
      Set-Content $tmp -Encoding UTF8
    $code = $tmp
  }
  & $csc /nologo /target:exe /platform:x64 /codepage:65001 /optimize+ "/out:$Out" $Refs $code | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "编译失败：$Out" }
  Write-Host ("  {0}  {1:N0} KB" -f (Split-Path $Out -Leaf), ((Get-Item $Out).Length / 1KB))
}

# 版本从低到高处理，最后一份就是最高版本，拿来做兜底副本
$labels = @($apis.Keys | Sort-Object { [double]$_ })
foreach ($lbl in $labels) {
  $d = $apis[$lbl]
  $suffix = $lbl -replace '\.', ''
  $major = [int]($lbl.Split('.')[0])
  Write-Host "V$lbl  $d"
  Build-Exe -Out (Join-Path $src "TIAVersionHost$suffix.exe") -Refs (Get-Refs $d) -Source (Join-Path $src 'Host.cs') -Compat $major
  Build-Exe -Out (Join-Path $src "TIAProjectBuilder$suffix.exe") -Refs (Get-Refs $d) -Source (Join-Path $src 'Builder.cs') -Compat 0
}

$top = $labels[-1] -replace '\.', ''
Copy-Item (Join-Path $src "TIAVersionHost$top.exe") (Join-Path $src 'TIAVersionHost.exe') -Force
Copy-Item (Join-Path $src "TIAProjectBuilder$top.exe") (Join-Path $src 'TIAProjectBuilder.exe') -Force
Write-Host ("兜底副本：TIAVersionHost.exe / TIAProjectBuilder.exe ← V{0}" -f $labels[-1])

# TiaGuiFix：真实 TIA GUI 会话写入起始画面/运行语言（反射加载各版本 Openness，只编一份）
$refdir = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
$guiRefs = @(
    '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
    ('/r:' + (Join-Path $refdir 'UIAutomationClient.dll')),
    ('/r:' + (Join-Path $refdir 'UIAutomationTypes.dll')),
    ('/r:' + (Join-Path $refdir 'WindowsBase.dll'))
)
& $csc /nologo /target:exe /platform:x64 /codepage:65001 /optimize+ "/out:$(Join-Path $src 'TiaGuiFix.exe')" @guiRefs (Join-Path $src 'TiaGuiFix.cs')
if ($LASTEXITCODE -ne 0) { throw '编译失败：TiaGuiFix.exe' }
Write-Host ("  TiaGuiFix.exe  {0:N0} KB" -f ((Get-Item (Join-Path $src 'TiaGuiFix.exe')).Length / 1KB))
