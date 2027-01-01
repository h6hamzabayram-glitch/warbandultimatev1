$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$game = "C:\Program Files (x86)\Steam\steamapps\common\MountBlade Warband"
if (-not (Test-Path (Join-Path $game "mb_warband.exe"))) {
    $game = (Read-Host "Warband klasorunun yolunu yapistir").Trim('"')
}
if (-not (Test-Path (Join-Path $game "mb_warband.exe"))) { throw "mb_warband.exe bulunamadi: $game" }

$python = "C:\Python27\python.exe"
if (-not (Test-Path $python)) { throw "Python 2.7 yok. C:\Python27 klasorune kur, sonra KUR.bat'i tekrar calistir." }

$module = Join-Path $game "Modules\NativeCoop"
if ((Test-Path $module) -and -not (Test-Path "${module}_yedek")) {
    Copy-Item $module "${module}_yedek" -Recurse
}

if (-not ((Test-Path (Join-Path $game "mb_warband_wse2.exe")) -and (Test-Path $module))) {
    Write-Host "Warband Together v0.0.91 indiriliyor..."
    $release = Invoke-RestMethod "https://api.github.com/repos/Night1099/WarbandTogether/releases/tags/v0.0.91"
    $asset = $release.assets | Where-Object { $_.name -like "*.zip" } | Select-Object -First 1
    if (-not $asset) { throw "Surumde zip bulunamadi." }
    $zip = Join-Path $env:TEMP $asset.name
    $ProgressPreference = "SilentlyContinue"
    Invoke-WebRequest $asset.browser_download_url -OutFile $zip
    Expand-Archive $zip -DestinationPath $game -Force
}

Write-Host "Mod derleniyor..."
$env:WB_EXPORT = ($module -replace "\\", "/") + "/"
& $python (Join-Path $here "wse2work\Native-Coop-master\run_module_build.py")
if ($LASTEXITCODE -ne 0) { throw "Derleme basarisiz. Yukaridaki hatayi kopyalayip gonder." }

Write-Host "Turkce ekleniyor..."
& $python (Join-Path $here "ceviri\turkce_ekle.py") $module
if ($LASTEXITCODE -ne 0) { throw "Turkce eklenemedi." }

Write-Host "Kopru derleniyor..."
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
& $csc /nologo /codepage:65001 /target:winexe "/out:$(Join-Path $game 'Kopru.exe')" /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $here "oda_koprusu\Kopru.cs")
if ($LASTEXITCODE -ne 0) { throw "Kopru derlenemedi." }

$settings = Join-Path $game "ayar.txt"
if (-not (Test-Path $settings)) { Copy-Item (Join-Path $here "oda_koprusu\ayar.txt") $settings }

Write-Host "Bitti. Kopru.exe'yi ac."
