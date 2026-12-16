<p align="center">
  <img src="docs/icon.png" alt="ZapWin icon" width="88" height="88">
</p>

<h1 align="center">ZapWin</h1>

<p align="center">
  <strong>WhatsApp, native and fast for Windows.</strong><br>
  Built with <strong>WinUI 3</strong> and a native <strong>Rust</strong> core — no Electron, no embedded browser.
</p>

<p align="center">
  <a href="#install"><strong>Download</strong></a> ·
  <a href="#features">Features</a> ·
  <a href="#link-your-phone">Link your phone</a> ·
  <a href="#build-from-source">Build from source</a> ·
  <a href="#credits--licenses">Credits &amp; licenses</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/UI-WinUI_3_%C2%B7_.NET_10-0078D4" alt="WinUI 3 and .NET 10">
  <img src="https://img.shields.io/badge/Core-Rust-00A884" alt="Rust core">
  <img src="https://img.shields.io/badge/Windows_10_%C2%B7_11-x64_%C2%B7_ARM64-24292F" alt="Windows x64 and ARM64">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-00A884" alt="MIT license"></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/mica-light.png">
    <img src="docs/screenshots/acrylic-dark.png" alt="ZapWin on Windows 11 showing chats, a live PDF preview, an interactive poll, a voice note, and floating frosted-glass bars">
  </picture>
</p>

**ZapWin** is a native WhatsApp desktop client for Windows 10/11 written in **C# / XAML (WinUI 3 + Windows App SDK)** with a native **Rust** engine (`zapwin-core`) powered by [`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust). It links to your phone as an end-to-end encrypted companion device, stores your history locally in SQLite, and embraces Windows 11 Fluent Design (**Mica** and **Acrylic**).

> [!NOTE]
> ZapWin is an independent open-source project and is **not affiliated with, sponsored by, or endorsed by** WhatsApp LLC or Meta Platforms, Inc.

## Gallery (Mica & Acrylic · Light & Dark)

| Mica · Dark | Mica · Light |
| :---: | :---: |
| <img src="docs/screenshots/mica-dark.png" alt="ZapWin with Mica material in dark mode"> | <img src="docs/screenshots/mica-light.png" alt="ZapWin with Mica material in light mode"> |
| **Acrylic · Dark** | **Acrylic · Light** |
| <img src="docs/screenshots/acrylic-dark.png" alt="ZapWin with Acrylic material in dark mode"> | <img src="docs/screenshots/acrylic-light.png" alt="ZapWin with Acrylic material in light mode"> |

## Features

| Area | What you can do |
|---|---|
| **Windows 11 Design** | Native **Mica** and **Acrylic** backdrops (with adjustable opacity), GPU-blurred floating header and composer bars, Light / Dark / System themes, custom chat wallpapers, and instant English / Spanish UI switching. |
| **Full Messaging** | Rich text formatting, quoted replies with media thumbnails, grouped reactions with sender details, pinned messages, favorite chats synced with mobile, edits, deletes, forwards, group `@mentions` (including `@all`), interactive polls, starred messages, on-demand older history loading, and an animated in-chat *typing / recording* bubble. |
| **Media & Creators** | Photos with **interactive crop & rotate**, **visual video trimmer with timeline** (send as video or GIF), **sticker studio** + `.wastickers` / `.zip` / Signal sticker pack importer, voice notes with interactive waveform scrubbing & pause/preview, PDF first-page previews, location maps, and an inline YouTube mini-player. |
| **Calls & Sections** | End-to-end encrypted **1:1 and group voice & video calls**, `call.whatsapp.com` call links, floating call window with draggable PiP & screen sharing, selectable mic / speaker / camera, **Communities**, **Channels**, 24-hour **Statuses**, and global search split across chats and messages. |
| **Groups & Contacts** | Full group administration (subject, description, group icon, member roles & permissions), profile editing (display name, about, avatar), and WhatsApp-synced contact saving. |
| **Windows & Privacy** | Interactive toast notifications with media previews and quick reply, automatic background presence handoff so mobile notifications stay reliable, seamless in-app auto-updates, HTTP CONNECT & SOCKS5/5h proxy support, multiple isolated local accounts, quick PIN lock (`Ctrl+L`), storage analyzer, and `.txt` / `.zip` chat export. |

## Install

Download the installer for your PC from [**GitHub Releases**](../../releases) and **double-click** to install:

- **`ZapWin-Setup-*-win-x64.exe`** — Windows 10 / 11 Intel & AMD PCs (64-bit)
- **`ZapWin-Setup-*-win-arm64.exe`** — Windows 11 ARM64 PCs (Snapdragon / Surface ARM)

No certificates, no .NET runtime, and no Windows App Runtime installation required.

## Link your phone

1. Open **ZapWin** — a QR code appears.
2. On your phone, open **WhatsApp → Settings → Linked devices → Link a device** and scan the QR code (or choose **Link with phone number** to pair using an 8-character code).
3. Your recent chats and messages sync automatically.

## Build from source

### Prerequisites

- **Windows 10 (1809+) or Windows 11** (`x64` or `arm64`)
- **[.NET 10 SDK](https://dotnet.microsoft.com/)**
- **[Rust toolchain](https://rustup.rs/)** (`msvc`) + **Visual Studio Build Tools** (*Desktop development with C++*)
- **[WinApp CLI](https://github.com/microsoft/winappcli)** (`winget install Microsoft.WinAppCli`)
- *(Optional)* **[FFmpeg](https://ffmpeg.org/)** on `PATH` (`winget install Gyan.FFmpeg`) for video/audio stickers, GIF conversion, and advanced video trimming

### Commands

```powershell
# 1. Build the native Rust core (zapwin-core.exe)
.\build-core.ps1

# 2. Build and run ZapWin (Release)
winapp run ZapWin -c Release --devtools off --detach

# 3. Build a classic Windows installer (.exe) with Inno Setup 6 (x64 or arm64)
.\build-installer.ps1 -Arch x64
```

## Credits & Licenses

ZapWin is released under the **[MIT License](LICENSE)** and builds upon the following open-source projects and services:

- **[`oxidezap/whatsapp-rust`](https://github.com/oxidezap/whatsapp-rust)** — Rust implementation of the WhatsApp multi-device and VoIP protocol.
- **[`crmne/zapfast`](https://github.com/crmne/zapfast)** — design, UX, and native desktop client inspiration.
- **[WinUI 3 / Windows App SDK](https://github.com/microsoft/WindowsAppSDK)** & **[.NET](https://dotnet.microsoft.com/)** (Microsoft, MIT) — native Windows 11 UI framework.
- **[SQLite](https://www.sqlite.org/)** (Public Domain) via [`rusqlite`](https://github.com/rusqlite/rusqlite) (MIT) — local message archive and metadata storage.
- **[OpenH264](https://github.com/cisco/openh264)** (Cisco, BSD-2-Clause) via `openh264` — video codec for video calls.
- **[FFmpeg](https://ffmpeg.org/)** (LGPL / GPL, optional external user-installed binary) — video/GIF transcoding, Opus voice notes, and animated stickers.
- **[OpenStreetMap](https://www.openstreetmap.org/copyright)** (© OpenStreetMap contributors, ODbL) — map tiles for location cards.
- **[Klipy](https://klipy.com/)** *(optional, with user-provided API key)* — built-in GIF search.
- **Notification sound** — *New Notification 040* by Universfield via [Pixabay](https://pixabay.com/) (Pixabay Content License).

---

<p align="center">
  Built for Windows 11 · <a href="LICENSE">MIT License</a>
</p>
