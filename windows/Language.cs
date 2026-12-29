namespace LiveCaptions;

sealed partial class CaptionsWindow
{
    private string language = "en";

    private static readonly IReadOnlyDictionary<string, string> Chinese = new Dictionary<string, string>
    {
        ["All microphones and playback"] = "全部麦克风和播放音源",
        ["All local apps and browser audio"] = "全部本地软件和全部网页",
        ["One microphone"] = "单个麦克风",
        ["All microphones"] = "全部麦克风",
        ["One local app"] = "单个本地软件",
        ["All local apps"] = "全部本地软件",
        ["One browser tab"] = "单个网页标签页",
        ["All browser audio"] = "全部网页（浏览器音频）",
        ["Black"] = "黑色",
        ["Gray"] = "灰色",
        ["White"] = "白色",
        ["Loading local models…"] = "正在加载本地模型…",
        ["Start captions"] = "开始字幕",
        ["Stop captions"] = "停止字幕",
        ["Audio source"] = "音源",
        ["Audio source · {0}"] = "音源 · {0}",
        ["Finding audio sources…"] = "正在查找音源…",
        ["Show translation"] = "显示译文",
        ["Distinguish speakers"] = "区分说话人",
        ["Always on top"] = "总在最上层",
        ["Display mode"] = "显示模式",
        ["Compact"] = "精简",
        ["Full history"] = "全文",
        ["Font size ({0:0})"] = "字号（{0:0}）",
        ["Increase"] = "增大",
        ["Decrease"] = "缩小",
        ["Restore default"] = "恢复默认",
        ["Caption width"] = "字幕条宽度",
        ["Narrow"] = "窄",
        ["Standard"] = "标准",
        ["Wide"] = "宽",
        ["Custom ({0:0})"] = "自定义（{0:0}）",
        ["Background"] = "背景",
        ["Save transcript…"] = "保存字幕…",
        ["Save transcript"] = "保存字幕",
        ["Close"] = "关闭",
        ["Language"] = "语言",
        ["Text files (*.txt)|*.txt|All files (*.*)|*.*"] = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
        ["Could not save the transcript."] = "无法保存字幕。",
        ["0% opaque · 100% transparent"] = "0% 不透明 · 100% 全透明",
        ["Background transparency"] = "背景透明度",
        ["Transparency"] = "透明度",
        ["Start playing audio in the target app first"] = "请先在目标软件中播放音频",
        ["No microphone is available"] = "没有可用的麦克风",
        ["Could not list audio sources: "] = "无法枚举音源：",
        ["Could not save settings. The application folder must be writable."] = "无法保存设置。请确认程序文件夹可写。",
        ["The caption engine exited. Run the launcher again to repair missing components."] = "字幕引擎已退出。请重新运行启动程序修复缺失的组件。",
        ["Could not load the caption engine. Run the launcher again to repair missing components."] = "无法加载字幕引擎。请重新运行启动程序修复缺失的组件。",
        ["The local models are ready."] = "本地模型已就绪。",
        ["Timed out while loading the local models."] = "模型加载超时。",
        ["Could not update speaker detection."] = "无法更新说话人分析设置。",
        ["Waiting for available audio sources."] = "正在等待可捕获的音源。",
        ["Capturing {0} audio source(s) locally."] = "正在本地采集 {0} 个音源。",
        [" {0} source(s) are temporarily unavailable."] = " {0} 个音源暂不可用。",
        [" Skipped {0} audio segment(s) to keep up."] = " 已跳过 {0} 段积压音频。",
        ["Capture stopped. Finishing remaining captions…"] = "已停止采集，正在处理剩余字幕…",
        ["Stopped."] = "已停止。",
        ["Choose a tab and share its audio in the browser. Captions will appear here."] = "请在浏览器选择标签页并勾选共享音频。字幕会显示在这里。",
        ["Browser tab capture stopped."] = "已停止网页字幕。",
        ["Showing local captions from the selected browser tab."] = "正在显示所选网页的本地字幕。",
        ["Caption service temporarily unavailable. Retrying…"] = "字幕服务暂不可用，正在重试。",
    };

    private string L(string english) =>
        language == "zh-CN" && Chinese.TryGetValue(english, out var translated) ? translated : english;

    private void SetLanguage(string value)
    {
        language = value == "zh-CN" ? "zh-CN" : "en";
        UpdateSourceBadge();
        QueueSettingsSave();
    }
}
