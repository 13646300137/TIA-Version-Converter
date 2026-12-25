<#
.SYNOPSIS
    屏连接补站引导 + 屏变量表补导（TIA 版本转换 · 第三步）

.DESCRIPTION
    背景（实测结论，勿再试错）：
      屏变量按“符号寻址”时，必须挂在“有伙伴站的集成 HMI 连接”上才能解析。
      Openness 的 HmiTarget.Connections.Import 只能造出“非集成连接”，
      Connection 类型没有可写的伙伴属性（set_Station 不支持）；
      V20 及更早版本的 Openness 整族没有 CommunicationConnections，
      V21+ 有 Create<T>(Node, DeviceItem, Node) 但对 Comfort 屏实测仍失败。
      => 集成连接只能由 TIA 界面产生。所以本脚本把“界面里点一下站”做成一次引导，
         其余（打开工程、补导全部屏变量表、保存、校验）全自动。

    用法：
      pwsh -File bind-hmi-stations.ps1 -Project "C:\out\plc\plc.ap20" -Xml "<导出目录>"
      加 -DryRun 只检查环境与路径，不动工程。

.NOTES
    每条屏：项目树 → HMI_x → 连接 → 站 列选 PLC_1（多 PLC 时选对应那台）→ 保存。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Project,
    [string]$Xml,
    [string]$Builder,
    [string]$TiaExe,
    [switch]$DryRun,
    [switch]$SkipWait
)

$ErrorActionPreference = 'Stop'
function Say($t) { Write-Host $t }

# ---------- 1. 工程与版本 ----------
if (-not (Test-Path -LiteralPath $Project)) { throw "找不到工程：$Project" }
$Project = (Resolve-Path -LiteralPath $Project).Path
$ext = [IO.Path]::GetExtension($Project).ToLowerInvariant().TrimStart('.')   # ap20

$verMap = @{
    'ap15_1' = 'V15.1'; 'ap16' = 'V16'; 'ap17' = 'V17'; 'ap18' = 'V18'
    'ap19' = 'V19'; 'ap20' = 'V20'; 'ap21' = 'V21'; 'ap21_1' = 'V21.1'
}
if (-not $verMap.ContainsKey($ext)) { throw "不认识的工程扩展名：$ext" }
$verName = $verMap[$ext]
$hostSuffix = switch ($ext) {
    'ap15_1' { '151' } 'ap16' { '16' } 'ap17' { '17' } 'ap18' { '18' }
    'ap19' { '19' } 'ap20' { '20' } 'ap21' { '21' } 'ap21_1' { '211' }
}

# ---------- 2. TIA 界面 exe ----------
if (-not $TiaExe) {
    $roots = @('D:\Program Files\Siemens\Automation', 'C:\Program Files\Siemens\Automation', 'C:\Program Files (x86)\Siemens\Automation')
    foreach ($r in $roots) {
        $p = Join-Path $r ("Portal {0}\bin\Siemens.Automation.Portal.exe" -f $verName)
        if (Test-Path -LiteralPath $p) { $TiaExe = $p; break }
    }
}
if (-not $TiaExe -or -not (Test-Path -LiteralPath $TiaExe)) { throw "没找到 $verName 的 TIA Portal 界面程序" }

# ---------- 3. 构建器（Builder）----------
if (-not $Builder) {
    $cands = @(
        (Join-Path $env:LOCALAPPDATA ("TIAVersionConverter\tools\TIAProjectBuilder{0}.exe" -f $hostSuffix)),
        (Join-Path $PSScriptRoot ("..\src\host\TIAProjectBuilder{0}.exe" -f $hostSuffix))
    )
    foreach ($c in $cands) { if (Test-Path -LiteralPath $c) { $Builder = (Resolve-Path -LiteralPath $c).Path; break } }
}
if (-not $Builder -or -not (Test-Path -LiteralPath $Builder)) { throw "没找到 TIAProjectBuilder$hostSuffix.exe，可用 -Builder 指定" }

# ---------- 4. 屏清单 ----------
$panels = @()
if ($Xml -and (Test-Path -LiteralPath $Xml)) {
    $hmiDir = Join-Path $Xml 'hmi'
    if (Test-Path -LiteralPath $hmiDir) {
        foreach ($d in Get-ChildItem -LiteralPath $hmiDir -Directory) {
            $conns = @()
            foreach ($cn in @('connections', 'connection')) {
                $connDir = Join-Path $d.FullName $cn
                if (Test-Path -LiteralPath $connDir) {
                    $conns += @(Get-ChildItem -LiteralPath $connDir -Filter *.xml | ForEach-Object { $_.BaseName })
                }
            }
            # 源工程导出的连接清单：名称|屏IP|屏接口|屏端口|伙伴PLC|伙伴端口|...
            $ct = Join-Path $d.FullName 'connections.txt'
            if (Test-Path -LiteralPath $ct) {
                foreach ($ln in (Get-Content -LiteralPath $ct)) {
                    if (-not $ln.Trim()) { continue }
                    $f = $ln.Split('|')
                    if ($f.Count -lt 2 -or -not $f[0].Trim()) { continue }
                    $partner = if ($f.Count -ge 5) { $f[4].Trim() } else { '' }
                    if ($partner) { $conns += ("{0} → 站={1}" -f $f[0].Trim(), $partner) }
                    else { $conns += $f[0].Trim() }
                }
            }
            $panels += [pscustomobject]@{ Panel = $d.Name; Connections = $conns }
        }
    }
}
if (-not $Xml) { $Xml = '' }

Say ''
Say '==================== TIA 版本转换 · 屏连接补站 ==================='
Say ("目标工程 : {0}" -f $Project)
Say ("目标版本 : {0}" -f $verName)
Say ("TIA 界面 : {0}" -f $TiaExe)
Say ("构建器   : {0}" -f $Builder)
if ($Xml) { Say ("导出目录 : {0}" -f $Xml) }
Say ''
if ($panels.Count -gt 0) {
    Say ("共有 {0} 台屏需要补站：" -f $panels.Count)
    foreach ($p in $panels) {
        $cs = if ($p.Connections.Count -gt 0) { $p.Connections -join '、' } else { '（源工程无连接 XML）' }
        Say ("  · {0}  →  连接 {1}" -f $p.Panel, $cs)
    }
}
Say ''
Say '在 TIA 里对每台屏做一次：'
Say '  项目树 → HMI_x → 连接 → 站(Station) 列 → 选对应的 PLC（如 PLC_1）'
Say '  全部改完后 → 保存工程（Ctrl+S）→ 关闭该工程（项目→关闭）'
Say '完成后回到这里按回车，脚本会自动补导全部屏变量表并保存。'
Say '==============================================================='
Say ''

if ($DryRun) { Say '[DryRun] 环境检查通过，未改动任何工程。'; return }

if (-not $SkipWait) {
    Start-Process -FilePath $TiaExe -ArgumentList ('"' + $Project + '"')
    Say '已启动 TIA，请按上面的清单补站。'
    [void](Read-Host '补站并保存/关闭工程后，按回车继续')
}

# ---------- 5. 补导屏变量表 ----------
if (-not $Xml) { throw '补导变量表需要 -Xml（源工程的导出目录）' }
Say '正在补导屏变量表 ...'
$env:TIA_BUILDER_LOG = '1'
$out = & $Builder --op tags --project $Project --xml $Xml --save 2>&1
$out | ForEach-Object { Say $_ }

$ok = $false
$last = ($out | Where-Object { $_ -match '^\s*\{' } | Select-Object -Last 1)
if ($last) { try { $ok = ($last | ConvertFrom-Json).ok } catch { $ok = $false } }

Say ''
if ($ok) { Say '屏变量表补导完成，工程已保存。' } else { Say '补导未全部成功，请查看上面的输出与 %TEMP%\tia-builder.log。' }
