<a name="readme-zh"></a>

# VoiceBridge

[English](README.md#readme-en)

VoiceBridge 在本机生成实时英文字幕和简体中文译文。使用条款见[许可证](LICENSE)。

## Windows

从 [GitHub Releases](https://github.com/Keery-Zhang/VoiceBridge/releases) 下载并运行 `VoiceBridge-Windows-x64.exe`。Windows 11 x64 无需预装 Node.js、.NET、npm 或 Visual Studio。

运行时、模型和设置统一存放在当前用户的 `%LOCALAPPDATA%\VoiceBridge`。首次启动会下载并校验缺失的组件，再打开字幕条。升级时会从 EXE 所在目录或 `%APPDATA%\VoiceBridge` 的旧版数据中复制设置，并复用通过校验的模型文件。原有文件会保留。下载中断后可以重新运行 EXE 补齐组件，准备完成后可离线生成字幕和译文。

模型优先从 Hugging Face 下载，失败时自动改用 HF-Mirror。两个来源的文件都必须与清单中固定的 SHA-256 校验值一致，才会安装。如果 HF-Mirror 跳转回 Hugging Face，启动器会报告两次下载的结果。

右键字幕条可切换音源、调整外观、保存字幕和更改语言。菜单有空间时从右侧展开，当前宽度档位有勾选标记。界面默认使用英文，可通过 **Language → 简体中文** 切换。语言选择和其他字幕设置会在下次启动时恢复。

在同一个 Windows 登录会话中再次运行 EXE，会唤出已有字幕条，并继续使用当前音源和已加载的模型。

仅收录一个网页时，选择 **音源 → 单个网页标签页**。在 Edge 或 Chrome 的 VoiceBridge 授权页开始共享，选中目标标签页并开启共享音频。字幕仍显示在 VoiceBridge 字幕条里，停止浏览器共享即可结束采集。

## 构建与测试

在装有 .NET SDK 10 和 Go 1.26 的 Windows x64 环境中运行以下命令。

```powershell
./scripts/build-windows.ps1
```

构建会在 `out/` 中生成一个 Windows 可执行文件。推送到 `main` 或提交拉取请求时，GitHub Actions 会编译、测试，并将通过测试的 EXE 保留为工作流产物。

创建版本标签和发布 GitHub Release 都需要项目所有者分别明确批准。发布时使用已有的版本标签，单独创建标签不会触发发布。

自动测试会从空的用户数据目录测试首次准备，并确认 EXE 所在目录保持干净。随后使用 `--offline` 测试离线启动、语音和翻译引擎、双语菜单、设置恢复和字幕导出。测试无需 API 密钥。麦克风、播放音源和单网页授权需要在实际设备上验证。

## macOS

开发版面向运行 macOS 14.2 或更高版本的 Apple Silicon Mac。在装有 Xcode 命令行工具、官方 Node.js 24.15.0 arm64 版本和 Python 3.11 或更高版本的环境中，运行以下命令构建并打开带本地临时签名的开发版。

```bash
bash scripts/build-macos.sh
open out/VoiceBridge.app
```

GitHub Actions 的 arm64 工作流会构建开发版并验证离线引擎。开发构建产物用于真机验收。正式发布前依次完成真机验收、Developer ID 签名、Apple 公证和干净 Mac 上的 Gatekeeper 验证。

## 真机验收

使用 Windows 11 x64 或运行 macOS 14.2 及以上的 Apple Silicon Mac。用两个内容不同的语音样本同时播放，验证各音源是否隔离。

| 检查项 | 通过标准 |
| --- | --- |
| 全部音源 | 扬声器播放和麦克风同时工作时，两路语音都能生成字幕，每路只出现一次。 |
| 麦克风 | 单个模式只收录选中的麦克风，全部模式还能收录第二支麦克风。验证允许、拒绝和重新开启麦克风权限。 |
| 本地播放器与浏览器 | 两个本地播放器和一个浏览器分别播放不同的语音。单个播放器模式只收录指定播放器。全部本地播放软件模式排除浏览器。全部网页模式收录同时播放的标签页并排除本地播放器。开始采集后再启动一个应用，检查能否识别新增音源。 |
| 单个网页 | 在当前版本的 Chrome 和 Edge 中，让同一窗口的两个标签页分别播放不同语音。在浏览器授权窗口选择其中一个，字幕只出现该页语音。分别验证取消授权、从浏览器停止共享和关闭已选标签页，随后重新选页可以恢复采集。 |
| 字幕和设置 | 检查英文逐词显示、完整句子和中文译文、说话人颜色、非语音提示过滤、两种显示模式、调整尺寸、透明度、语言、重启后的设置恢复和 UTF-8 文本导出。 |
| 离线重启 | 首次准备完成后断网，确认无需账号或 API 密钥即可生成英文字幕和中文译文。 |
| macOS 签名 | 在干净的 Mac 上用 `codesign`、`xcrun stapler validate` 和 `spctl` 验证发布包，正常打开后重新检查麦克风和系统音频权限。 |

单网页选源使用浏览器授权。应用内选源只有在目标浏览器通过同样的音源隔离和授权撤销测试后才会启用。
