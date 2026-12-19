# Compilar Prometheus 4

Usa Windows x64, PowerShell y el SDK .NET 10.0.404 fijado en `global.json`. El script publica Client, McpBridge y MgtLive como aplicaciones autónomas con .NET 10.0.15. CEF conserva sus archivos auxiliares.

```powershell
./Build.ps1
./Test.ps1
```

Para compilar sin red, usa el repositorio local `Dependencies/NuGet` de la carpeta de preparación, con los paquetes de los archivos `packages.lock.json`.

```powershell
./Build.ps1 -Offline
```

Si usas un SDK extraído en una carpeta, indica su `dotnet.exe` con `-Dotnet` y define `DOTNET_ROOT` y `DOTNET_ROOT_X64` con la carpeta del SDK para que el ejecutor de pruebas encuentre el runtime.

Para generar una entrega completa, usa como origen el portable extraído de Prometheus 4. Pasa su raíz a `-ToolsDirectory` y la subcarpeta `Runtime` a `-RuntimeDirectory`. Así se incorporan FFmpeg con sus DLL, yt-dlp y los modelos y runtimes de IA. Los componentes de terceros mantienen sus avisos originales.

```powershell
./Build.ps1 -Offline -ToolsDirectory 'RUTA-PORTABLE' -RuntimeDirectory 'RUTA-PORTABLE/Runtime'
./Test.ps1 -RuntimeDirectory 'RUTA-PORTABLE/Runtime'
```

GitHub Actions ejecuta pruebas de lógica que pueden correr sin GPU ni modelos. La suite local incluye las pruebas gráficas nativas. [Instalación](INSTALACION.md) · [Publicación](PUBLICACION.md)

La documentación del instalador 3.24.0 se conserva como referencia histórica. La entrega de Prometheus 4 se publica como portable por partes.
