# ZapWin

Cliente nativo de WhatsApp para Windows 11 construido con **WinUI 3 + Windows App SDK** (C# / XAML) y un motor nativo en Rust (`zapwin-core`) impulsado por [`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust). Inspirado visualmente en [ZapFast](https://github.com/crmne/zapfast).

> [!NOTE]
> ZapWin es un proyecto independiente de código abierto y no está afiliado, patrocinado ni respaldado por WhatsApp LLC ni Meta Platforms, Inc.

## Descarga directa (Windows x64 y ARM64)

Cada versión publicada en **GitHub Releases** incluye instaladores nativos autocontenidos (no requieren instalar .NET ni Windows App Runtime aparte):
- **`ZapWin-*-win-x64.msix`** — PCs Windows 10 / 11 Intel y AMD (64 bits)
- **`ZapWin-*-win-arm64.msix`** — PCs Windows 11 ARM64 (Snapdragon / Surface ARM)
- **`ZapWin-Certificate.cer`** + **`Install-ZapWin.ps1`** — script de instalación en 1 clic

## Características principales

### Interfaz nativa de Windows 11 (WinUI 3)
- **Fluent Design nativo**: `MicaBackdrop`, barra de título personalizada, temas `Claro`, `Oscuro` y `Sistema` persistentes, y fondos de chat personalizables (doodles vectoriales, paleta de colores o imagen propia).
- **Fuente de emojis estilo WhatsApp**: renderizado de emojis a color en mensajes y selector rápido de emojis, GIFs y stickers.
- **Integración con Windows 11**: notificaciones Toast interactivas con previsualización de fotos, stickers, vídeos y audios, **respuesta rápida directa desde la notificación**, respeto de chats silenciados, badge de no leídos en la barra de tareas, inicio automático opcional y bandeja del sistema (`System Tray`).
- **Alto rendimiento y virtualización**: carga diferida (`x:Load`) de subárboles de burbujas, caché de imágenes débil, cola de eventos coalescida en UI y registro automático de fallos en `%LOCALAPPDATA%\ZapWin\crash.log`.

### Mensajería, editor de vídeo y multimedia
- **Vinculación real multidispositivo**: enlace mediante **código QR** o **código de 8 caracteres por número de teléfono**.
- **Recortador visual de vídeo con línea de tiempo**: al enviar un vídeo se abre un editor con vista previa en vivo, tira de fotogramas, extremos arrastrables para recortar inicio/fin, opción de silenciar audio y envío directo como vídeo o como GIF animado.
- **Estudio de creación de stickers**: crea stickers desde imágenes (vista previa 512×512 con recorte 1:1 o fondo transparente), GIFs o vídeos (con línea de tiempo visual arrastrable de hasta 5 s), soporte de **stickers con audio** y metadatos EXIF personalizados de **nombre de paquete y autor**.
- **Multimedia completa**: visor Lightbox para fotos y vídeos, reproducción inline automática de GIFs, notas de voz con grabación por micrófono y control de velocidad (`1x / 1.5x / 2x`), documentos (PDF y otros) y envío mediante selector, arrastrar y soltar o `Ctrl+V`.
- **Previsualizaciones enriquecidas**: tarjetas OpenGraph de enlaces con miniatura, **minireproductor integrado de YouTube**, y **mapas interactivos** para ubicaciones compartidas.
- **Menciones y grupos**: autocompletado de `@menciones` en grupos, resolución de nombres de agenda y mapeos `LID ↔ teléfono`, encuestas interactivas, respuestas citadas, reacciones, mensajes destacados (`★`), edición y eliminación estándar, reenvío, mensajes temporales y sincronización de chats eliminados/vaciados desde el teléfono.
- **Llamadas VoIP y videollamadas E2EE**: llamadas de voz (`voip-mlow` + WASAPI) y videollamadas H.264 (`openh264` + cámara nativa).
- **Comunidades, Canales y Estados**: vistas dedicadas para comunidades, canales (newsletters) y estados de 24 h.
- **Multi-cuenta y privacidad**: soporte de múltiples perfiles aislados en `%LOCALAPPDATA%\ZapWin\accounts\<id>\`, bloqueo rápido por PIN (`Ctrl+L`) y exportación de chats a `.txt`.

## Requisitos previos para compilar localmente

- **Windows 10 (1809+) o Windows 11 (x64 o ARM64)**
- **[.NET 10 SDK](https://dotnet.microsoft.com/)**
- **[Rust toolchain](https://rustup.rs/)** (`x86_64-pc-windows-msvc` o `aarch64-pc-windows-msvc`)
- **Visual Studio Build Tools** con *Desarrollo para el escritorio con C++*
- **[WinApp CLI](https://github.com/microsoft/winappcli)** (`winget install Microsoft.WinAppCli`)
- *(Opcional)* **[FFmpeg](https://ffmpeg.org/)** en el `PATH` (`winget install Gyan.FFmpeg`) para crear stickers animados/con audio desde vídeos o recortar formatos MKV/WebM/AVI

## Cómo compilar, ejecutar y empaquetar

1. **Compila el motor nativo en Rust (`zapwin-core.exe`)**:
   ```powershell
   .\build-core.ps1
   ```
2. **Compila y ejecuta ZapWin (Release)**:
   ```powershell
   winapp run ZapWin -c Release --devtools off --detach
   ```
3. **Genera un instalador MSIX autocontenido (`x64` o `arm64`)**:
   ```powershell
   .\package-msix.ps1 -Arch x64 -SelfContained
   ```

## Compilación automática y Releases en GitHub Actions

El repositorio incluye [`.github/workflows/build-and-release.yml`](.github/workflows/build-and-release.yml):
- Cada `push` o `pull_request` a `main` compila y empaqueta **Windows x64** (`windows-latest`) y **Windows ARM64** (`windows-11-arm`).
- Al publicar un tag de versión (o lanzar el workflow manualmente con un `release_tag`), se genera automáticamente una **GitHub Release** con los `.msix` firmados para `x64` y `arm64`, el certificado `.cer`, `Install-ZapWin.ps1` y `SHA256SUMS.txt`:
  ```powershell
  git tag v1.0.0
  git push origin v1.0.0
  ```
- *(Opcional)* Si añades los secretos `MSIX_CERT_BASE64` y `MSIX_CERT_PASSWORD` en tu repositorio de GitHub, los paquetes se firmarán con tu propio certificado.

## Arquitectura del repositorio

```text
├── .github/workflows/      # CI/CD y Releases automáticas para Windows x64 + ARM64
├── ZapWin/                 # Aplicación cliente WinUI 3 (C# / XAML / MVVM)
│   ├── Controls/           # Controles propios (VideoTrimmerControl, InlineGifView, ChatWallpaperView…)
│   ├── Helpers/            # Caché de imágenes, formateador de texto/emojis/menciones
│   ├── Models/             # Modelos observables y DTOs JSON
│   ├── Services/           # Bridge NDJSON, recortador de vídeo, notificaciones, audio/vídeo, previews
│   └── ViewModels/         # Lógica de presentación y cola coalescida de eventos
├── zapwin-core/            # Motor nativo en Rust sobre whatsapp-rust (SQLite WAL + NDJSON)
├── build-core.ps1          # Script de compilación Release de zapwin-core (x64 / arm64)
└── package-msix.ps1        # Script de empaquetado MSIX con WinApp CLI
```

## Créditos y licencia

- Protocolo WhatsApp multidispositivo y VoIP: [`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust)
- Inspiración de diseño y experiencia de escritorio: [`crmne/zapfast`](https://github.com/crmne/zapfast)
- Licencia: [MIT](LICENSE)
