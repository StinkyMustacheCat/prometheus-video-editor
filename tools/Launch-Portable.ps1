$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot 'Prometheus.Client.exe'
if (!(Test-Path -LiteralPath $client -PathType Leaf)) { throw "Falta el ejecutable: $client" }
if ($args.Count -gt 0) {
    if ($args.Count -ne 1 -or $args[0] -ne '--portable-diagnostics') { throw 'Argumento portable desconocido.' }
    $process = Start-Process -FilePath $client -WorkingDirectory $PSScriptRoot -ArgumentList $args -NoNewWindow -Wait -PassThru
    exit $process.ExitCode
}
Start-Process -FilePath $client -WorkingDirectory $PSScriptRoot
