$ErrorActionPreference = 'Stop'
$portable = $PSScriptRoot
$client = Join-Path $portable 'Prometheus.Client.exe'
if (!(Test-Path -LiteralPath $client)) { throw 'Falta Prometheus.Client.exe.' }
$profile = Join-Path (Split-Path $portable) 'Prometheus-4-Perfil'
$pipe = 'Prometheus-4-' + [guid]::NewGuid().ToString('N')
$directories = @{
    LOCALAPPDATA = 'Local'; APPDATA = 'Roaming'; TEMP = 'Temp'; TMP = 'Temp'
    PROMETHEUS_RECOVERY_ROOT = 'Recuperacion'; PROMETHEUS_EXPORT_QUEUE_ROOT = 'Cola'
    PROMETHEUS_PRERENDER_CACHE_ROOT = 'Prerender'; PROMETHEUS_PREVIEW_PROXY_ROOT = 'Proxies'
    PROMETHEUS_WAVEFORM_CACHE = 'Ondas'; PROMETHEUS_LEGACY_WAVEFORM_CACHE = 'Ondas'
    PROMETHEUS_THUMBNAIL_CACHE_ROOT = 'Miniaturas'; PROMETHEUS_AUTH_TEMP = 'Autenticacion'
}
foreach ($key in $directories.Keys) {
    $path = Join-Path $profile $directories[$key]
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    [Environment]::SetEnvironmentVariable($key, $path, 'Process')
}
$settings = @{
    PROMETHEUS_PREVIEW_SETTINGS = 'preview.json'; PROMETHEUS_PRERENDER_SETTINGS_PATH = 'prerender.json'
    PROMETHEUS_PROCESSING_SETTINGS_PATH = 'procesamiento.json'; PROMETHEUS_RECENT_PROJECTS = 'recientes.json'
    PROMETHEUS_WEB_SETTINGS = 'web.txt'
}
foreach ($key in $settings.Keys) {
    [Environment]::SetEnvironmentVariable($key, (Join-Path $profile $settings[$key]), 'Process')
}
$env:PROMETHEUS_RUNTIME_ROOT = Join-Path $portable 'Runtime'
$env:PROMETHEUS_RECOVERY_INCLUDE_LEGACY = '0'
$env:PROMETHEUS_MCP_PIPE_NAME = $pipe
$env:PYTHONDONTWRITEBYTECODE = '1'
$bridge = Join-Path $portable 'McpBridge\Prometheus.McpBridge.exe'
@{ mcpServers = @{ 'prometheus-4' = @{ command = $bridge; args = @(); env = @{ PROMETHEUS_MCP_PIPE_NAME = $pipe } } } } |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $profile 'mcp.json') -Encoding utf8
Start-Process -FilePath $client -WorkingDirectory $portable
Write-Host "Prometheus 4 iniciado. Perfil: $profile"
