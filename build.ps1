# QuickOCR 醫院端重新編譯：只用 Windows 內建的 .NET Framework 編譯器，不用安裝任何東西
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) { Write-Host "找不到 csc.exe：$csc" -ForegroundColor Red; exit 1 }

$wm = Join-Path $env:WINDIR 'System32\WinMetadata'
$refs = @()
foreach ($n in 'Windows.Foundation','Windows.Globalization','Windows.Graphics','Windows.Media','Windows.Storage') {
    $p = Join-Path $wm "$n.winmd"
    if (-not (Test-Path $p)) { Write-Host "找不到 $p（這台可能不是 Windows 10/11）" -ForegroundColor Red; exit 1 }
    $refs += $p
}

# 這幾個是 WinRT 互通需要的轉接組件；先找 Framework 資料夾，再找 GAC
$gac = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
foreach ($n in 'System.Runtime.WindowsRuntime','System.Runtime','System.Threading.Tasks','System.Runtime.InteropServices.WindowsRuntime') {
    $p = Join-Path $fw "$n.dll"
    if (-not (Test-Path $p)) {
        $hit = Get-ChildItem -Path (Join-Path $gac $n) -Filter "$n.dll" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { $p = $hit.FullName } else { $p = $null }
    }
    if ($p) { $refs += $p } elseif ($n -eq 'System.Runtime.WindowsRuntime') { Write-Host "找不到 $n.dll" -ForegroundColor Red; exit 1 }
}

$cscArgs = @('/nologo','/target:winexe','/optimize+','/codepage:65001','/platform:anycpu',
          "/out:$(Join-Path $here 'QuickOCR.exe')",'/r:System.Windows.Forms.dll','/r:System.Drawing.dll')
foreach ($r in $refs) { $cscArgs += "/r:$r" }
$srcFiles = @(Get-ChildItem -Path (Join-Path $here 'src') -Filter *.cs -ErrorAction SilentlyContinue)
if ($srcFiles.Count -eq 0) { Write-Host "找不到原始碼：$(Join-Path $here 'src')" -ForegroundColor Red; exit 1 }
foreach ($f in $srcFiles) { $cscArgs += $f.FullName }

Write-Host "編譯中…"
& $csc @cscArgs
if ($LASTEXITCODE -eq 0) { Write-Host "完成：$(Join-Path $here 'QuickOCR.exe')" -ForegroundColor Green }
else { Write-Host "編譯失敗（上面的錯誤訊息請整段拍照或複製給 Kiwi 的 AI 助理）" -ForegroundColor Red }
exit $LASTEXITCODE
