# Cursara Screen Recorder — Fase 1

## Requisitos para compilar

### 1. .NET 8 SDK
Descarga e instala el SDK (no el Runtime):
https://dotnet.microsoft.com/en-us/download/dotnet/8.0

Elige: **.NET 8.0 SDK → Windows x64**

Verifica con:
```
dotnet --version
```
Debe mostrar `8.x.x`.

### 2. FFmpeg
1. Descarga la build para Windows desde:  
   https://www.gyan.dev/ffmpeg/builds/  
   → Descarga `ffmpeg-release-essentials.7z`

2. Extrae y copia `ffmpeg.exe` al directorio del ejecutable compilado:
   ```
   CursaraRecorder\bin\Debug\net8.0-windows10.0.19041.0\
   ```
   O agrégalo al PATH del sistema para que sea accesible globalmente.

---

## Compilar y ejecutar

```cmd
cd C:\laragon\www\CursaraRecorder
dotnet build
dotnet run
```

Para publicar como ejecutable standalone:
```cmd
dotnet publish -c Release -r win-x64 --self-contained true
```
El resultado estará en `bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\`

---

## Uso

1. **Seleccionar ventana**: Elige la ventana a capturar (ej. Chrome).
2. **Seleccionar región**: Haz clic en "✎ Seleccionar" → aparece un overlay sobre esa ventana. Arrastra para seleccionar el área del reproductor de video.
3. **Configurar**: FPS, calidad (CRF), duración máxima, carpeta de salida.
4. **Grabar**: Haz clic en "⏺ INICIAR GRABACIÓN". Puedes usar otras aplicaciones mientras graba.
5. **Detener**: Botón "⬛ DETENER" o automáticamente al cumplirse la duración.

## Limitaciones conocidas (Fase 1)

- **Ventana minimizada**: `PrintWindow` no captura ventanas minimizadas. Mantén la ventana objetivo visible (puede estar detrás de otras ventanas, eso sí funciona).
- **Sin audio**: La Fase 1 genera video sin audio (flag `-an` en FFmpeg). Se añade en Fase 2 con WASAPI.
- **DRM**: Contenido protegido (Netflix, Disney+) muestra pantalla negra. Es una limitación del sistema operativo.
- **FFmpeg requerido**: El archivo MP4 se genera usando FFmpeg por stdin pipe.

## Arquitectura

```
Models/
  WindowInfo.cs        — Datos de una ventana (handle, título, proceso)
  CaptureRegion.cs     — Rectángulo de captura (coordenadas físicas)
  RecordingSettings.cs — FPS, CRF, carpeta, duración máxima

Services/
  WindowEnumerator.cs      — Enumera ventanas via EnumWindows
  ScreenCaptureService.cs  — Captura via PrintWindow (PW_RENDERFULLCONTENT)
  FfmpegEncoderService.cs  — Pipe stdin → FFmpeg → MP4/H.264
  RecordingManager.cs      — Orquesta captura + codificación + timer

Views/
  MainWindow.xaml/.cs           — UI principal
  RegionSelectorWindow.xaml/.cs — Overlay para selección de región
```

## Fase 2 (pendiente)

- Audio del sistema (WASAPI) y micrófono
- Pausa/reanudación real (el encoder se pausa también)
- Windows Graphics Capture como alternativa a PrintWindow (mejor rendimiento)
- Aceleración por hardware (NVENC/AMF/QSV)
- Indicador de nivel de audio en tiempo real
- Preview en miniatura durante grabación
