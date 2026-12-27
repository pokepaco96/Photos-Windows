<div align="center">

<img src="src/PhotosWindows.App/Assets/AppIcon.png" width="96" alt="">

# Photos Windows

**Your photos and videos, organised on your own PC. No cloud, no accounts, and your originals are never touched.**

[![CI](https://github.com/pokepaco96/Photos-Windows/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pokepaco96/Photos-Windows/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/pokepaco96/Photos-Windows?label=release)](https://github.com/pokepaco96/Photos-Windows/releases/latest)
[![MIT licence](https://img.shields.io/badge/licence-MIT-blue)](LICENSE)

[**Download for Windows**](https://github.com/pokepaco96/Photos-Windows/releases/latest) · [Documentation (in Spanish)](docs/README.md) · [Español](README.md)

<img src="docs/images/library.webp" alt="The library, with photos grouped by day">

</div>

## What it does

- **Organises without moving anything.** It indexes photos where they are, or copies them to a folder of yours by year and month. It finds duplicates and similar photos.
- **Finds things.** Search by words, date, camera or type. Albums, rule-based smart albums, keywords and favourites.
- **Edits without destroying.** Crop, light, colour and styles. The original file never changes and you can always go back to it.
- **Protects.** Backups checked file by file, plus a separate copy of your originals in ordinary folders that opens without the app.
- **It is fast.** It indexes 4,000 small photos in one second and opens a 12 MP photo in 32 ms on a mid-range PC ([how it was measured](docs/PERFORMANCE.md), in Spanish).

<table>
  <tr>
    <td width="50%"><img src="docs/images/viewer.webp" alt="The viewer with the information panel"><br><b>Viewer</b>: zoom down to the pixels of the photo, video, and every detail of the shot.</td>
    <td width="50%"><img src="docs/images/editor.webp" alt="The editor with the light and colour controls"><br><b>Editor</b>: changes show at once and can be undone.</td>
  </tr>
  <tr>
    <td><img src="docs/images/places.webp" alt="The Places map with photos grouped by area"><br><b>Places</b>: a map that works offline.</td>
    <td><img src="docs/images/memories.webp" alt="Suggested memories, each with its explanation"><br><b>Memories</b>: each one explains why it appears.</td>
  </tr>
</table>

It can also group **People**, if you turn it on: faces are analysed on your PC and you type the names. Available in English and Spanish.

<sub>The pictures in the screenshots are computer-generated landscapes. The screenshots show the app in Spanish.</sub>

## Install

1. Download the ZIP of the [latest release](https://github.com/pokepaco96/Photos-Windows/releases/latest).
2. Extract it to a folder and open `PhotosWindows.exe`. Nothing else needs to be installed.
3. Create a library and choose the folder with your photos.

It runs on Windows 11 and Windows 10 (1809 or later), 64-bit. HEIC, AVIF and RAW need the image extensions from Microsoft Store: “HEIF Image Extensions”, “AV1 Video Extension” and “Raw Image Extension”.

> [!NOTE]
> The program is not signed yet, so Windows SmartScreen may ask you to confirm before opening it. Each release publishes the SHA-256 of the ZIP so that you can check it. If your antivirus blocks the download, do not turn it off: [tell us](https://github.com/pokepaco96/Photos-Windows/issues).

## Privacy

There are no accounts, no telemetry and no sync. The app only goes online if you ask it to download the People models (about 39 MB), and it sends nothing from your library.

## Before you trust it with your collection

This is a 0.x version. It has about 860 automated tests and 88 scenarios that use the app as a person would, but always with synthetic data. Still to do:

- systematic hands-on testing with real files from many cameras and phones, with an iPhone connected, with Narrator, and at 150 and 200 % display scaling;
- an installer and a signed program.

Always keep another copy of your photos. If something goes wrong, [open an issue](https://github.com/pokepaco96/Photos-Windows/issues), in English or Spanish, without attaching photos or personal data.

## Development

C#, .NET 10 and WinUI 3. The core builds and is tested on Windows, Linux or macOS; the app needs Windows.

```bash
# Core and tests
dotnet test PhotosWindows.Core.slnf -c Release
# App (Windows only)
dotnet build src/PhotosWindows.App/PhotosWindows.App.csproj -c Release -p:Platform=x64
```

The [development guide](docs/DEVELOPMENT.md), the [architecture](docs/ARCHITECTURE.md) and the [decision records](docs/decisions/README.md) are in Spanish.

## Licence

[MIT](LICENSE): you may use, modify and redistribute it as long as you keep the copyright notice. Third-party components have [their own licences](docs/THIRD_PARTY_NOTICES.md). The rights to the data used to train the People models are unresolved, which is why they are not included in the app ([review](docs/research/FACE_MODELS_REVIEW.md), in Spanish).

“Photos Windows” is a working name. The project is not affiliated with Apple or Microsoft.
