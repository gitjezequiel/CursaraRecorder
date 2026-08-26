# Cursara Screen Recorder

Grabador de pantalla para Windows construido con WPF/.NET 8 y la Windows Graphics Capture API.

## Características

- Enumeración de ventanas abiertas para seleccionar qué grabar
- Selección de región rectangular dentro de la ventana
- Controles Start / Pause / Resume / Stop
- Temporizador de tiempo transcurrido
- Duración máxima programable
- FPS configurable: 30 o 60
- Calidad CRF configurable (H.264)
- Salida MP4/H.264 via FFmpeg
- Captura con Windows Graphics Capture API — funciona aunque haya otras ventanas encima
- UI oscura

## Requisitos

- Windows 10 versión 2004 (build 19041) o superior
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
- **ffmpeg.exe** — colócalo en la misma carpeta que `CursaraRecorder.exe`

### Obtener FFmpeg

1. Descarga la build estática desde [gyan.dev/ffmpeg/builds](https://www.gyan.dev/ffmpeg/builds/)  
   → Elige **ffmpeg-release-essentials.zip**
2. Extrae y copia `ffmpeg.exe` junto al ejecutable de la app

## Compilar desde fuente

```bash
git clone https://github.com/gitjezequiel/CursaraRecorder.git
cd CursaraRecorder
dotnet build -c Release
```

El ejecutable queda en `bin\Release\net8.0-windows10.0.19041.0\CursaraRecorder.exe`.  
Copia `ffmpeg.exe` en esa misma carpeta antes de ejecutar.

## Uso

1. Selecciona una ventana del desplegable
2. Haz clic en **Seleccionar región** y arrastra para recortar el área
3. Ajusta FPS, calidad y carpeta de salida
4. Haz clic en **INICIAR GRABACIÓN**
5. Haz clic en **DETENER** cuando termines — el MP4 se guarda automáticamente

## Stack técnico

| Componente | Tecnología |
|---|---|
| UI | WPF / .NET 8 |
| Captura | Windows Graphics Capture API (WGC) |
| GPU → CPU | `SoftwareBitmap.CreateCopyFromSurfaceAsync` |
| D3D device | SharpDX |
| Encoding | FFmpeg (libx264) via stdin pipe |

## Roadmap

- [ ] Captura de audio (micrófono / sonido del sistema)
- [ ] Encoding por hardware AMD AMF / NVIDIA NVENC
- [ ] Grabación de pantalla completa / monitor
- [ ] Overlay de teclas pulsadas
