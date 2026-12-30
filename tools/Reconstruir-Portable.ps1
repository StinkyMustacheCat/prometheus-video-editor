param([string]$Destino = (Join-Path $PSScriptRoot 'Prometheus-Extraido'))
$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'MANIFIESTO-PARTES.json') -Raw | ConvertFrom-Json
$version = [string]$manifest.version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Versión no válida.' }
$expected = "Prometheus-$version"
# Conservar la lectura de la entrega 4.0.0 publicada.
if ($version -eq '4.0.0' -and $manifest.portable_directory -eq 'Prometheus-4') { $expected = 'Prometheus-4' }
if ($manifest.archive -cne "$expected-Portable.zip" -or $manifest.portable_directory -cne $expected) {
    throw 'El nombre del ZIP o de la carpeta no corresponde a la versión del manifiesto.'
}
$target = [IO.Path]::GetFullPath($Destino)
if (Test-Path -LiteralPath $target) { throw "El destino ya existe: $target" }
if ($manifest.parts.Count -lt 1) { throw 'El manifiesto debe describir todas las partes.' }
$size = [long]0
$index = 0
foreach ($part in $manifest.parts) {
    $index++
    $name = '{0}.{1:D3}' -f $manifest.archive,$index
    if ($part.name -ne $name -or $part.bytes -le 0 -or $part.bytes -gt 1950000000) { throw "Parte no válida: $name" }
    $path = Join-Path $PSScriptRoot $name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Falta la parte: $name" }
    if ((Get-Item -LiteralPath $path).Length -ne $part.bytes -or (Get-FileHash -LiteralPath $path).Hash -ne $part.sha256) {
        throw "Parte incorrecta: $name"
    }
    $size += $part.bytes
    Write-Host "Verificada: $name"
}
if ($size -ne $manifest.archive_bytes) { throw 'El tamaño total de las partes es incorrecto.' }
New-Item -ItemType Directory -Path $target | Out-Null
$archive = Join-Path $target $manifest.archive
$output = [IO.File]::Open($archive,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
try {
    foreach ($part in $manifest.parts) {
        $inputStream = [IO.File]::OpenRead((Join-Path $PSScriptRoot $part.name))
        try { $inputStream.CopyTo($output,8MB) } finally { $inputStream.Dispose() }
    }
} finally { $output.Dispose() }
if ((Get-FileHash -LiteralPath $archive).Hash -ne $manifest.archive_sha256) { throw 'El ZIP reconstruido no coincide con su SHA-256.' }
& (Join-Path $env:SystemRoot 'System32\tar.exe') -xf $archive -C $target
if ($LASTEXITCODE -ne 0) { throw 'Falló la extracción del ZIP.' }
$portable = Join-Path $target $manifest.portable_directory
if (!(Test-Path -LiteralPath (Join-Path $portable 'Prometheus.Client.exe'))) { throw 'Falta el ejecutable extraído.' }
Write-Host "Prometheus $version extraído en $portable"
Write-Host 'Ejecuta Abrir Prometheus 4.cmd dentro de esa carpeta.'
