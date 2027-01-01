# Warband'daki Native Turkce metinlerini moda ekler; modun kendi cevirileri korunur.
$native = Join-Path $PSScriptRoot "Modules\Native\languages\tr"
$target = Join-Path $PSScriptRoot "Modules\NativeCoop\languages\tr"
if (-not (Test-Path $native)) { throw "Native Turkce dosyalari yok. Bu dosyayi Warband klasorunden calistir." }
New-Item -ItemType Directory -Force $target | Out-Null
foreach ($file in Get-ChildItem $native -Filter *.csv) {
    $path = Join-Path $target $file.Name
    $lines = @(if (Test-Path $path) { Get-Content $path -Encoding UTF8 })
    $keys = @{}
    foreach ($line in $lines) { $keys[$line.Split('|')[0]] = $true }
    $extra = @(Get-Content $file.FullName -Encoding UTF8 | Where-Object { $_.Contains('|') -and -not $keys[$_.Split('|')[0]] })
    [IO.File]::WriteAllLines($path, [string[]]($lines + $extra))
}
Write-Host "Turkce hazir."
