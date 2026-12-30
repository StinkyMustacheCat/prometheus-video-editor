param([Parameter(Mandatory)][string]$RuntimeDirectory)
$ErrorActionPreference = 'Stop'
$removed = 0
foreach ($origin in Get-ChildItem -LiteralPath $RuntimeDirectory -Recurse -File -Filter 'direct_url.json') {
    if ($origin.Directory.Name -notlike '*.dist-info') { continue }
    $metadata = Get-Content -LiteralPath $origin.FullName -Raw | ConvertFrom-Json
    if ($metadata.url -notmatch '^file:') { continue }

    # PEP 610 records how an installed wheel was obtained. A machine-local
    # wheel path is not used by the runtime and should not be redistributed.
    $record = Join-Path $origin.Directory.FullName 'RECORD'
    if (Test-Path -LiteralPath $record -PathType Leaf) {
        $entry = '^' + [regex]::Escape($origin.Directory.Name + '/direct_url.json') + ','
        $lines = [IO.File]::ReadAllLines($record) -notmatch $entry
        [IO.File]::WriteAllLines($record, [string[]]$lines)
    }
    Remove-Item -LiteralPath $origin.FullName
    $removed++
}
Write-Host "Removed machine-local Python wheel origins: $removed"
