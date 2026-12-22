<div align="center">

<h1>
  <img src="src/Noctis/Assets/Icons/Noctis.ico" width="48" align="absmiddle" />&nbsp;Noctis
</h1>

**A music player that respects what's yours. Zero tracking, total control.**

[![Discord](https://img.shields.io/badge/DISCORD-JOIN%20SERVER-5865F2?style=for-the-badge&logo=discord&logoColor=white&labelColor=4F4F4F)](https://discord.gg/BNCDZQUVx7) &nbsp; [![Downloads](https://img.shields.io/github/downloads/heartached/Noctis/total?color=E74856&style=for-the-badge&cacheSeconds=600)](https://github.com/heartached/Noctis/releases) &nbsp; [![Support](https://img.shields.io/badge/SUPPORT-BUY%20ME%20A%20COFFEE-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black&labelColor=4F4F4F)](https://buymeacoffee.com/heartached)

[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-blue.svg?style=for-the-badge)]()

</div>

---

## Screenshots

#### Artist pages

![Artist page](docs/images/screenshot-1.png)

#### Word-by-word karaoke lyrics

![Lyrics page](docs/images/screenshot-2.png)

#### Cover Flow

![Cover Flow](docs/images/screenshot-3.png)

#### Themes & accent colors

![Appearance settings](docs/images/screenshot-4.png)

---

## Install

**Windows**, via a package manager:

```powershell
# winget
winget install heartached.Noctis

# Scoop (add the bucket once, then install)
scoop bucket add extras
scoop install extras/noctis

# Chocolatey (in a terminal run as administrator)
choco install noctis
```

The Scoop package keeps its library and settings in Scoop's `persist\noctis\data`
folder, so it starts with its own library rather than an installer copy's.

Or download the installer or portable zip from the
[latest release](https://github.com/heartached/Noctis/releases/latest).

**macOS and Linux**: download the `.dmg`, the `.deb` (x64, for Debian, Ubuntu, Mint, Zorin OS
and other Debian-based distros), the AppImage (x64) or the `.tar.gz` (x64 and ARM64) from the
[latest release](https://github.com/heartached/Noctis/releases/latest).
The `.dmg` and the AppImage ship with everything they need. The `.deb` installs VLC's libraries
from your distro as dependencies, and the `.tar.gz` needs them installed (see
[libvlc](#native-dependency-libvlc) below).

**Self-hosting**: `noctis-server` is the same library scanner and OpenSubsonic API
without a window, for a NAS, a VPS or Docker. Grab `noctis-server-linux-x64.tar.gz`
or `noctis-server-linux-arm64.tar.gz` from the
[latest release](https://github.com/heartached/Noctis/releases/latest), or build the image:

```sh
docker build -t noctis-server .
docker run -d --name noctis -p 4747:4747 -v /path/to/music:/music:ro -v noctis-data:/data noctis-server
docker exec -it -u app noctis /app/noctis-server user add alice
```

Options and client notes are in [docs/SELF-HOSTING.md](docs/SELF-HOSTING.md).

**Windows 7 (community port)**: Noctis itself needs Windows 10 or newer. A community
member keeps an unofficial Windows 7 port at
[majordark8139/Noctis](https://github.com/majordark8139/Noctis). It is not built,
tested or supported by this project, so use it at your own risk and report its
problems on that repository.

---

<h2 align="center">Features</h2>

<table>
<tr>
<td width="50%" valign="top" align="center">

**Playback**

- **Plays almost anything** — FLAC, ALAC, WAV, AIFF, APE, WavPack, MP3, AAC, OGG, Opus, WMA and more, plus audio CDs.
- **Bit-perfect exclusive output** on Windows, at each track's own sample rate.
- **Gapless playback with true crossfade**, adjustable 1–12s.
- **AutoMix** — blends one song into the next using tempo and key.
- **ReplayGain** — track, album or auto, with a built-in loudness scanner.
- **Equalizer** — up to 10 bands, 18 presets and a curve you can drag.
- **Playback speed and pitch** control.
- **Sleep timer** — with a fade out at the end.
- **Mono audio** and **headphone surround**.
- **Format converter** and **spectrogram**.

**Library**

- **Songs, Albums, Artists, Folders and Playlists** — with smart playlists and ratings.
- **Tag editor** — artwork and metadata search from Deezer, MusicBrainz and Apple Music.
- **Artist pages** — top songs, videos, biography and similar artists.
- **Hi-Res Lossless badges** — bit depth and sample rate shown for every file.
- **Duplicate finder and file organizer**, plus a **Wishlist** for albums you don't own yet.
- **Playlist import and export** — M3U, CSV or JSON files, or a Deezer or TIDAL link.
- **Command palette** — search the whole library with Ctrl+K.
- **Listening stats** — with a Wrap for any period and a yearly Wrapped story you can save as a video.

**Privacy**

- **No telemetry, analytics or ads**, and no account needed.

</td>
<td width="50%" valign="top" align="center">

**Lyrics**

- **Word-by-word karaoke lyrics** — fetched automatically and kept offline.
- **Reads every common format** — LRC, word-level LRC, TTML and plain text.
- **Lyrics editor and Lyrics Studio** — time lyrics on your own machine.
- **Full screen lyrics** — with the cover's colors behind them.
- **Music videos** and video backgrounds on the lyrics page.

**Look and feel**

- **Themes and accent colors** — Dark, Gray, Midnight, Ink, Smoke, Light or System, a custom theme editor and Liquid Glass.
- **Cover Flow and animated covers** — plus vinyl, CD or cassette artwork you can drag like a DJ.
- **Mini player** — with lyrics, queue and search.
- **Tray icon** — close or minimize to the tray.

**Connect**

- **Stream from your server** — Jellyfin, Navidrome or any Subsonic server.
- **Share your own library** with Subsonic apps, or self-host `noctis-server` ([guide](docs/SELF-HOSTING.md)).
- **Sync between two computers** — favorites, ratings, play counts and playlists (Settings › Account & Devices).
- **Scrobbling** to Last.fm and ListenBrainz, **Discord Rich Presence** and media keys.
- **Plugins** — official ones a click away in Settings › Plugins.
- **Local API** — other apps can read and control playback over HTTP ([docs](docs/LOCAL-API.md)).

**Languages**

English, Arabic, Dutch, French, German, Japanese, Korean, Persian, Russian, Spanish, Turkish, Simplified Chinese and Traditional Chinese

</td>
</tr>
</table>

---

## Plugins

Noctis can be extended three ways, from safest to most powerful:

- **Content packs**: themes, lyrics presets and languages as plain JSON, with no code. They keep working in restricted mode. See [Content packs](docs/PLUGINS.md#content-packs).
- **Local API**: HTTP + JSON on 127.0.0.1 for Stream Deck buttons, OBS overlays and scripts in any language. Nothing runs inside Noctis. See the [Local API reference](docs/LOCAL-API.md).
- **Plugins**: .NET libraries built on the `Noctis.Plugins.Abstractions` SDK, with a `plugin.json` manifest and permissions, installed from a .zip. See the [plugin guide](docs/PLUGINS.md).

Official plugins install in one click from Settings › Plugins: A-B Loop, Add from YouTube, Album Roulette, Album Town, Chords, Lyric Motion, Mixxx and True Shuffle.

Community plugins start off (restricted mode) and ask for approval before they run. Sample plugins, a sample content pack and Local API examples are in [`samples/`](samples/).

---

## Build

```bash
git clone https://github.com/heartached/Noctis
cd Noctis
dotnet run --project src/Noctis/Noctis.csproj
```

**Requirements:** .NET 10 SDK

Supported platforms: Windows 10/11 (x64), macOS 12+ (Intel and Apple Silicon), Linux (x64 and ARM64).

### Native dependency: libvlc

The released `.dmg`, AppImage and Windows downloads already carry everything they
need, and the `.deb` pulls libvlc in as a dependency. This matters if you are building
from source or running the Linux `.tar.gz`.

- **Windows:** bundled automatically via NuGet, nothing to install.
- **macOS:** install [VLC](https://www.videolan.org/vlc/), which Noctis loads from
  `/Applications/VLC.app`. Packaged release builds bundle their own copy of VLC
  inside the app, so a downloaded Noctis needs no VLC install.
  ```bash
  brew install --cask vlc
  ```
- **Linux:** install via your package manager. Noctis loads the runtime library
  (`libvlc.so.5`), so the `-dev` package is not needed (it works too). The released
  AppImage bundles libvlc and its plugins, so it runs without this.
  ```bash
  # Debian/Ubuntu
  sudo apt install libvlc5 vlc-plugin-base
  # Fedora
  sudo dnf install vlc-devel
  # Arch
  sudo pacman -S vlc
  ```

### Running a downloaded build (macOS / Linux)

The macOS and Linux artifacts on the [Releases page](https://github.com/heartached/Noctis/releases)
are unsigned self-contained builds.

**macOS**, using the portable zip:
```bash
unzip Noctis-osx-arm64.zip
xattr -dr com.apple.quarantine Noctis.app   # remove Gatekeeper quarantine flag
open Noctis.app
```

**Linux**, using the `.deb` (Debian/Ubuntu-based distros). Noctis then appears in your
app menu and can be pinned to the dock; to update, install the next release's `.deb` the same way:
```bash
sudo apt install ./Noctis-linux-amd64.deb
```

Or the AppImage (needs glibc 2.35 or newer: Ubuntu 22.04, Debian 12 or later):
```bash
chmod +x Noctis-x86_64.AppImage
./Noctis-x86_64.AppImage
```

Or the portable tarball, which extracts without a top-level folder:
```bash
mkdir noctis && tar -xzf Noctis-linux-x64.tar.gz -C noctis
chmod +x noctis/Noctis
./noctis/Noctis
```

### Build for another OS

```bash
dotnet publish src/Noctis/Noctis.csproj -c Release -r linux-x64   --self-contained
dotnet publish src/Noctis/Noctis.csproj -c Release -r osx-arm64   --self-contained
dotnet publish src/Noctis/Noctis.csproj -c Release -r osx-x64     --self-contained
dotnet publish src/Noctis/Noctis.csproj -c Release -r linux-arm64 --self-contained
```

### Build the server

```bash
dotnet publish src/Noctis.Server/Noctis.Server.csproj -c Release -r linux-x64 --self-contained
docker build -t noctis-server .
```

---

## Star History

[![Star History Chart](https://star-history.dera.page/svg?repos=heartached/Noctis&type=Date)](https://star-history.dera.page/#heartached/Noctis&Date)

---

## Feedback

If you have any feedback about bugs, feature requests, etc. about the app, please let me know through [issues](https://github.com/heartached/Noctis/issues).

Yours Truly, heartached.

---

## Privacy

No telemetry. No analytics. No crash reporting. No ads. No account needed.

Noctis only goes online for the features that need it: checking GitHub for a new version, fetching lyrics, artwork and metadata for your music, and talking to the services you connect yourself (Last.fm, ListenBrainz, Discord, your own media server). Your library and your listening history stay on your computer.

---

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org). The application is in review, so current releases are not signed yet.

- Committers and reviewers: [heartached](https://github.com/heartached)
- Approvers: [heartached](https://github.com/heartached)

Signed files are built from this repository by GitHub Actions, and every release is approved by hand. See [Privacy](#privacy) for what the app sends over the network.

---

## License

MIT, see [LICENSE](LICENSE)

Bundled font: [Vazirmatn](https://github.com/rastikerdar/vazirmatn) (Persian and Arabic text), SIL Open Font License 1.1, see [OFL.txt](src/Noctis.UI/Assets/Fonts/Vazirmatn/OFL.txt)

---

> [!WARNING]
> Windows may flag the installer as untrusted because it isn't code-signed. This is normal for indie software and the app is safe to use.
