<p align="center">
  <img src="docs/icon.png" alt="Icono de ZapWin" width="88" height="88">
</p>

<h1 align="center">ZapWin</h1>

<p align="center">
  <strong>WhatsApp nativo, ligero y fluido para Windows 11.</strong><br>
  Construido con <strong>WinUI 3</strong> y un motor nativo en <strong>Rust</strong>, sin Electron ni navegador embebido.
</p>

<p align="center">
  <a href="#instalación"><strong>Descargar</strong></a> ·
  <a href="#características">Características</a> ·
  <a href="#vincular-tu-teléfono">Vincular teléfono</a> ·
  <a href="#compilar-desde-el-código-fuente">Compilar</a> ·
  <a href="#créditos-y-licencias">Créditos y licencias</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/UI-WinUI_3_%C2%B7_.NET_10-0078D4" alt="WinUI 3 y .NET 10">
  <img src="https://img.shields.io/badge/Core-Rust-00A884" alt="Motor en Rust">
  <img src="https://img.shields.io/badge/Windows_10_%C2%B7_11-x64_%C2%B7_ARM64-24292F" alt="Windows x64 y ARM64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/Licencia-MIT-00A884" alt="Licencia MIT"></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/mica-light.png">
    <img src="docs/screenshots/acrylic-dark.png" alt="ZapWin en Windows 11 mostrando chats, previsualización de PDF, encuesta interactiva, nota de voz y barras flotantes con desenfoque">
  </picture>
</p>

**ZapWin** es un cliente de escritorio nativo de WhatsApp para Windows 10/11 escrito en **C# / XAML (WinUI 3 + Windows App SDK)** con un motor nativo en **Rust** (`zapwin-core`) impulsado por [`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust). Se vincula a tu teléfono como dispositivo complementario con cifrado de extremo a extremo, almacena tu historial en SQLite local y se integra de forma nativa con Fluent Design (**Mica** y **Acrylic**).

> [!NOTE]
> ZapWin es un proyecto independiente de código abierto y **no está afiliado, patrocinado ni respaldado** por WhatsApp LLC ni Meta Platforms, Inc.

## Galería (Mica y Acrylic · Claro y Oscuro)

| Mica · Oscuro | Mica · Claro |
| :---: | :---: |
| <img src="docs/screenshots/mica-dark.png" alt="ZapWin con material Mica en modo oscuro"> | <img src="docs/screenshots/mica-light.png" alt="ZapWin con material Mica en modo claro"> |
| **Acrylic · Oscuro** | **Acrylic · Claro** |
| <img src="docs/screenshots/acrylic-dark.png" alt="ZapWin con material Acrylic en modo oscuro"> | <img src="docs/screenshots/acrylic-light.png" alt="ZapWin con material Acrylic en modo claro"> |

## Características

| Área | Qué incluye |
|---|---|
| **Diseño Windows 11** | Materiales nativos **Mica** y **Acrylic** (con control de opacidad), barras flotantes con desenfoque GPU, temas Claro / Oscuro / Sistema y fondos de chat personalizables. |
| **Mensajería completa** | Texto enriquecido, respuestas citadas, reacciones agrupadas con detalle de participantes, edición, eliminación, reenvío, `@menciones` en grupos, encuestas interactivas, mensajes destacados y burbuja animada de *«escribiendo…»* / *«grabando audio…»*. |
| **Multimedia y creadores** | Fotos, **recortador visual de vídeo con línea de tiempo** (vídeo o GIF), **estudio de stickers** (imagen, GIF o vídeo, con audio y metadatos EXIF de autor/paquete), notas de voz con forma de onda y pausa/previsualización, previsualización de PDFs, mapas de ubicación y minireproductor de YouTube. |
| **Llamadas y secciones** | Llamadas de voz y videollamadas E2EE, **Comunidades**, **Canales**, **Estados** de 24 h y búsqueda global separada en chats y mensajes. |
| **Integración con Windows** | Notificaciones interactivas con previsualización y respuesta rápida, respeto del modo *No molestar* y chats silenciados/archivados, icono en bandeja del sistema, badge de no leídos y arranque opcional con Windows. |
| **Privacidad y cuentas** | Múltiples cuentas locales aisladas, bloqueo rápido por PIN (`Ctrl+L`), análisis de espacio en disco y exportación de chats. Todo se guarda únicamente en tu equipo. |

## Instalación

Descarga el instalador para tu arquitectura desde [**GitHub Releases**](../../releases):

- **`ZapWin-*-win-x64.msix`** — PCs Windows 10 / 11 Intel y AMD (64 bits)
- **`ZapWin-*-win-arm64.msix`** — PCs Windows 11 ARM64 (Snapdragon / Surface ARM)
- **`ZapWin-Certificate.cer`** + **`Install-ZapWin.ps1`** — instalador automático en un clic

Los paquetes son autocontenidos (no requieren instalar .NET ni Windows App Runtime aparte).

## Vincular tu teléfono

1. Abre **ZapWin** y aparecerá un código QR.
2. En tu teléfono abre **WhatsApp → Ajustes → Dispositivos vinculados → Vincular un dispositivo** y escanea el QR (o elige **Vincular con número de teléfono** para usar un código de 8 caracteres).
3. Tus chats y mensajes recientes se sincronizarán automáticamente.

## Compilar desde el código fuente

### Requisitos

- **Windows 10 (1809+) o Windows 11** (`x64` o `arm64`)
- **[.NET 10 SDK](https://dotnet.microsoft.com/)**
- **[Rust toolchain](https://rustup.rs/)** (`msvc`) + **Visual Studio Build Tools** (*Desarrollo para el escritorio con C++*)
- **[WinApp CLI](https://github.com/microsoft/winappcli)** (`winget install Microsoft.WinAppCli`)
- *(Opcional)* **[FFmpeg](https://ffmpeg.org/)** en el `PATH` (`winget install Gyan.FFmpeg`) para stickers de vídeo/audio, conversión de GIFs y recortes de vídeo avanzados

### Comandos

```powershell
# 1. Compilar el motor nativo en Rust (zapwin-core.exe)
.\build-core.ps1

# 2. Compilar y ejecutar ZapWin en Release
winapp run ZapWin -c Release --devtools off --detach

# 3. Empaquetar instalador MSIX autocontenido (x64 o arm64)
.\package-msix.ps1 -Arch x64 -SelfContained
```

### Probar la interfaz sin cuenta (`--mockup`)

Para explorar la interfaz con datos de ejemplo sin conectar ninguna cuenta de WhatsApp:

```powershell
.\Scripts\launch-mockup.ps1
```

## Créditos y licencias

ZapWin se distribuye bajo la licencia **[MIT](LICENSE)** y se apoya en el trabajo de los siguientes proyectos y servicios de código abierto:

- **[`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust)** — implementación en Rust del protocolo multidispositivo y VoIP de WhatsApp.
- **[`crmne/zapfast`](https://github.com/crmne/zapfast)** — inspiración de diseño, estructura y experiencia de escritorio nativa.
- **[WinUI 3 / Windows App SDK](https://github.com/microsoft/WindowsAppSDK)** y **[.NET](https://dotnet.microsoft.com/)** (Microsoft, licencia MIT) — interfaz nativa de Windows 11.
- **[SQLite](https://www.sqlite.org/)** (Dominio Público) vía [`rusqlite`](https://github.com/rusqlite/rusqlite) (MIT) — almacenamiento local de historial y metadatos.
- **[OpenH264](https://github.com/cisco/openh264)** (Cisco, BSD-2-Clause) vía `openh264` — códec de vídeo para videollamadas.
- **[FFmpeg](https://ffmpeg.org/)** (LGPL / GPL, binario externo opcional instalado por el usuario) — conversión de vídeo, GIFs, audio Opus y stickers animados.
- **[OpenStreetMap](https://www.openstreetmap.org/copyright)** (© colaboradores de OpenStreetMap, licencia ODbL) — mosaicos de mapa para tarjetas de ubicación.
- **[Klipy](https://klipy.com/)** *(opcional, con clave API propia del usuario)* — buscador integrado de GIFs.
- **Efecto de notificación** — *New Notification 040* por Universfield vía [Pixabay](https://pixabay.com/) (licencia de contenido de Pixabay).

---

<p align="center">
  Hecho para Windows 11 · <a href="LICENSE">Licencia MIT</a>
</p>
