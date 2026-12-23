# VoiceBridge

VoiceBridge is a private preview for invited collaborators. It provides offline English captions and Simplified Chinese translation from Windows audio.

## Windows

Download `VoiceBridge-Windows-x64.exe` from the private GitHub Releases page. Keep it in a writable folder and run it. An ordinary Windows 11 x64 computer does not need Node.js, .NET, npm, or Visual Studio preinstalled.

On first launch VoiceBridge verifies and downloads missing components into the local `runtime/` and `engine/` folders, then launches the caption window. A read-only location uses your profile's VoiceBridge folder. Running the same EXE again retries missing components and keeps completed ones. After preparation, captions and translations work offline.

Right-click the caption strip for audio source, appearance, transcript export, and language. English is the default. Choose **Language → 简体中文** to switch. The chosen language is saved with the other caption settings.

For one browser tab, choose **Audio source → One browser tab**. In Edge or Chrome, open the VoiceBridge permission page, start sharing, select the target tab, and enable its audio. Captions remain in VoiceBridge. Stop the browser sharing session to revoke capture. The single-tab mode uses the browser's permission dialog.

## Build and test

From an x64 Windows environment with .NET SDK 10 and Go 1.26 available:

```powershell
./scripts/build-windows.ps1
```

The build creates one Windows executable in `out/`. GitHub Actions builds and tests it on pull requests. Pushing a build tag such as `build-v0.1.0` requests a private prerelease tagged `v0.1.0` after the Windows test passes.

The automated smoke test starts from an empty app folder and prepares the verified assets. It then uses `--offline` to require an existing complete cache and checks real engine startup, bilingual menus, settings, and transcript export. Microphone, playback and single-tab consent require a separate actual-device check. The test has no API key requirement.

## macOS

Apple Silicon development and real-device acceptance are separate from the Windows release. macOS binary distribution requires Developer ID signing and notarization before a release asset is published.
