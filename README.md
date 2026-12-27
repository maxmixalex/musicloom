# MusicLoom

<p align="center">
  <img src="assets/musicloom.svg" width="112" height="112" alt="MusicLoom icon" />
</p>

MusicLoom is a compiled Windows-first music-library organizer and synchronization tool for keeping a desktop library and a mobile-player library consistent.

It is a compiled rewrite of a personal Python `musicorg` workflow originally built around **MusicBee → Salt Player (Android)**. The rewrite focuses first on preserving the existing organization, lyrics, cover, and playlist behavior while removing the Python/NumPy/PythonMonkey/WASM/PyNCM runtime stack and making unchanged libraries genuinely incremental.

> **Status:** active SAT. Native AFP, Netease WEAPI, recipe-aware incremental state, atomic/resumable sync, legacy-compatible lyric writing for ID3/Vorbis/MP4, and a library-first WinUI 3 desktop UI are in place.

## Why a rewrite?

The old tool works, but its hottest recognition path crosses several runtimes:

```text
Audio → PyAV → NumPy → Python list → PythonMonkey → JS → WASM → PyNCM → Netease
```

MusicLoom's target is:

```text
Audio → native PCM → native AFP → small WEAPI client
```

A second goal is more important than microbenchmarks: after an initial successful sync, an unchanged library should require **zero metadata parsing, zero Netease requests, and zero audio-file writes**.

## Projects

- `MusicLoom.Core` — configuration, incremental state, LRC, library layout, playlist mapping, dry-run planning
- `MusicLoom.Metadata` — streaming/seek-based read adapter; currently ATL.NET
- `MusicLoom.Tagging` — mutation adapter; TagLib# with exact legacy ID3 payloads
- `MusicLoom.AudioFingerprint` — native implementation of the recovered Netease fingerprint algorithm
- `MusicLoom.Netease` — minimal WEAPI client for fingerprint matching and lyrics
- `MusicLoom.Cli` — diagnostics / automation frontend, NativeAOT
- `MusicLoom.App` — Windows UI using WinUI 3
- `MusicLoom.Tests` — golden/regression harness
- `MusicLoom.FormatCorpus` — pinned real-container lyric mutation corpus (FLAC/Ogg/Opus/M4A)

## Local MCP server

Open **Settings → MCP** to enable authenticated Streamable HTTP on the local machine. The service is off by default. Configure tool permissions in your client before allowing changes. See the [Bridge setup and tool permissions guide (中文)](docs/mcp.md).

## Dry-run scanning

MusicLoom currently scans the same seven formats as the Python tool:

`.mp3`, `.flac`, `.m4a`, `.ogg`, `.wav`, `.opus`, `.wma`.

A scan produces `Unchanged`, `New`, `Modified`, or `Error` entries and does **not** modify music files. If a source file matches its persistent state entry and its destination still exists, MusicLoom skips metadata parsing entirely.

ATL.NET is isolated behind `ITrackMetadataReader` and is used for scanning because it reads through stream/seek-oriented parsers. TagLibSharp2 0.6.0 currently uses `ReadAllBytes` in its file readers, so it is not used on the scan hot path. Mutation is separate: `MusicLoom.Tagging` uses classic TagLib# 2.3.0 with explicit format classes, avoiding its reflection-based factory in NativeAOT code.

## Windows audio decoding

Recognition uses a composite NativeAOT-safe Windows decoder instead of assuming every format is available through system codecs:

- MP3 → NLayer
- WAV → NAudio PCM reader
- Ogg Vorbis → NAudio.Vorbis / NVorbis
- Opus → Concentus.Oggfile / Concentus
- FLAC / M4A / WMA → Windows Media Foundation

All seven legacy formats are exercised against pinned real/synthetic fixtures in both managed and NativeAOT runs.

## Native AFP progress

The fingerprint implementation no longer depends on the old Emscripten module. Current golden checks include:

- the decoded wire payload for a zero PCM vector captured from the original WASM;
- exact peak coordinates for a deterministic 24,000-sample reference vector;
- amplitude tolerance checks against the recovered implementation.

The remaining fidelity work is focused on FFT floating-point ordering for pathological boundary inputs. Normal recognition is designed around the same peak representation and wire format as the original client.

## Development CLI

```text
musicloom fingerprint-pcm <3s-8khz-mono-f32le.pcm>
musicloom config-check [config.json]
musicloom state-info [.musicloom/state.json]
musicloom scan [config.json] [.musicloom/state.json]
```

`scan` is read-only and prints pending changes.

## Windows UI

The WinUI 3 app is organized around the music library rather than the internal planner:

- **Library** — searchable/sortable tracks with album art, sync status, resizable details, player-style lyrics, properties, context actions, and manual NetEase matching.
- **Playlists** — browse MusicBee playlists and the tracks MusicLoom exports for Salt Player.
- **Activity** — recent scans, syncs, recoveries, and user-visible errors.
- **Settings** — auto-saved library, lyrics, language, Acrylic, and accent-color preferences.

Scanning stays off the UI thread and never modifies the source library. Sync runs transactionally and can be cancelled; completed/partial state is checkpointed so the next refresh resumes safely.

## Configuration

`config.example.json` mirrors the current Python configuration shape so migration does not require inventing new user-facing policy yet.

## Build

Core projects target .NET 10. CI runs regression tests and NativeAOT CLI publishing on the `home-docker` runner. The SAT WinUI 3 app is currently published self-contained with JIT on GitHub's Windows runner, while Windows NativeAOT remains covered by the core/audio regression executables.

See [`docs/architecture.md`](docs/architecture.md), [`docs/legacy-behavior.md`](docs/legacy-behavior.md), and the first [`SAT checklist`](docs/sat-01.md).


## Licensing note

MusicLoom source remains MIT. The mutation layer depends on TagLib# 2.3.0, which is LGPL-2.1-only. NativeAOT can statically link managed dependencies into the native executable, so binary distributors must also satisfy the LGPL requirements applicable to that distribution model. See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
