<a name="readme-en"></a>

# VoiceBridge

[简体中文](README.zh-CN.md#readme-zh)

VoiceBridge provides offline English captions and Simplified Chinese translation. See the [license](LICENSE) for usage terms.

## Windows

Download `VoiceBridge-Windows-x64.exe` from [GitHub Releases](https://github.com/Keery-Zhang/VoiceBridge/releases) and run it. An ordinary Windows 11 x64 computer does not need Node.js, .NET, npm, or Visual Studio preinstalled.

VoiceBridge stores its runtime, models, and settings in `%LOCALAPPDATA%\VoiceBridge`. On first launch it downloads and verifies missing components before opening the caption window. On upgrade it copies settings and reuses checksum-verified model files from an earlier installation beside the EXE or under `%APPDATA%\VoiceBridge`. Existing files in those folders are left in place. Running the EXE again retries missing components. After preparation, captions and translations work offline.

Model downloads try Hugging Face first and retry through HF-Mirror if the original download fails. Both sources must match the same pinned SHA-256 checksum before any model is installed. If HF-Mirror redirects back to Hugging Face, the launcher reports both download attempts.

Right-click the caption strip for audio source, appearance, transcript export, and language. Menus open on the right when space permits. The current width preset is checked. English is the default. Choose **Language → 简体中文** to switch. The chosen language is saved with the other caption settings.

Running the EXE again in the same Windows session restores the existing caption strip and keeps its current audio source and models.

For one browser tab, choose **Audio source → One browser tab**. In Edge or Chrome, open the VoiceBridge permission page, start sharing, select the target tab, and enable its audio. Captions remain in VoiceBridge. Stop the browser sharing session to revoke capture. The single-tab mode uses the browser's permission dialog.

## Build and test

From an x64 Windows environment with .NET SDK 10 and Go 1.26 available:

```powershell
./scripts/build-windows.ps1
```

The build creates one Windows executable in `out/`. GitHub Actions builds and tests it on pushes to `main` and on pull requests, then saves the tested EXE as a workflow artifact.

Version tags and GitHub Releases each require explicit approval from the project owner. An approved release uses its existing version tag, and creating a tag does not publish a release.

The automated smoke test prepares a clean per-user data folder and checks that the EXE folder stays clean. It then uses `--offline` to require an existing complete cache and checks real engine startup, bilingual menus, settings, and transcript export. Microphone, playback and single-tab consent require a separate actual-device check. The test has no API key requirement.

## macOS

The development build targets Apple Silicon on macOS 14.2 or later. Use Xcode command-line tools, the official Node.js 24.15.0 arm64 build, and Python 3.11 or later to produce a locally ad-hoc-signed development app.

```bash
bash scripts/build-macos.sh
open out/VoiceBridge.app
```

The arm64 Actions workflow builds the app and checks the packaged offline engines. Its development artifact is for device acceptance. A macOS release follows real-device acceptance, Developer ID signing, Apple notarization, and Gatekeeper verification on a clean Mac.

## Device acceptance

Use an ordinary Windows 11 x64 machine or an Apple Silicon Mac running macOS 14.2 or later. Use two distinct spoken samples and sources to verify isolation.

| Check | Pass condition |
| --- | --- |
| Combined audio | With speaker playback and a microphone active at the same time, both sources produce captions and neither stream is duplicated. |
| Microphones | One-microphone mode captions only the selected input. All-microphone mode also captions a second input. Exercise grant, denial and re-enabling microphone access. |
| Playback apps and browsers | Two local players and a browser play distinct speech. A single player captures just that player's speech. All playback apps exclude browser playback. All browser tabs exclude the players and include simultaneous tabs. Start an app after capture begins and check recovery. |
| One browser tab | In current Chrome and Edge, play distinct speech from two tabs in the same window. Select one in the browser's authorized chooser. Only the selected tab appears in captions. Cancel sharing, stop via the browser, and close the selected tab. Each action ends the capture and a new selection restores it. |
| Captions and settings | Check streaming English, final sentences and their Chinese translations, speaker coloring, suppression of sound cues, both window modes, resize, background opacity, language, persistence after restart, and UTF-8 transcript export. |
| Offline restart | After preparation, disconnect the network. Capture English speech and check that both the original and Chinese translation appear without accounts or API keys. |
| macOS signing | On a clean Mac, verify the release with `codesign`, `xcrun stapler validate`, and `spctl`, then open normally and repeat the microphone and system-audio permission checks. |

The one-tab menu intentionally opens the browser's authorized sharing flow. An in-app picker would replace that flow only after passing the same isolation and revocation checks with the intended browser versions.
