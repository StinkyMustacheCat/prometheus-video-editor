$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot 'Prometheus.Client.exe'
if (!(Test-Path -LiteralPath $client -PathType Leaf)) { throw "Falta el ejecutable: $client" }
Start-Process -FilePath $client -WorkingDirectory $PSScriptRoot
