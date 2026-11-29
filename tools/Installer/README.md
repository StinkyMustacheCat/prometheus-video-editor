# Instalador WinForms de Prometheus 3.24.1

El árbol de código se archiva desde el commit publicado. Para crear el instalador, incorpora el editor, MGT, MCP, el runtime de .NET y FFmpeg desde una compilación 3.24.1 verificada antes de la publicación. SAM, Whisper y yt-dlp se obtienen desde las direcciones fijas de `RuntimeLock.json`. Cada instalación comprueba tamaño y SHA-256 antes de utilizar un archivo.

Requiere Git, Python 3.11 o posterior y .NET SDK 10.0.404 para compilar. En Windows PowerShell, desde la raíz del repositorio y con una carpeta de generación vacía:

```powershell
$stage = 'D:/Prometheus-setup-build'
$portable = 'D:/Prometheus-3.24.1'
$delivery = 'D:/Prometheus-setup-release'
py -3 tools/Installer/PreparePayload.py $stage payload $portable $delivery
py -3 tools/Installer/PreparePayload.py $stage base $portable
py -3 tools/Installer/PreparePayload.py $stage source (git rev-parse HEAD)
dotnet restore tools/Installer/Prometheus.Setup.csproj --locked-mode
dotnet publish tools/Installer/Prometheus.Setup.csproj -c Release --no-restore -p:SetupPayloadDir=$stage -o "$delivery/Release-assets"
```

`$portable` debe contener `FILES-SHA256.json` de la compilación verificada. Para reconstruir esta entrega, comprueba que el inventario del paso `payload` coincida con el del commit. Las licencias del instalador y su runtime se conservan en este árbol y dentro de la instalación.
