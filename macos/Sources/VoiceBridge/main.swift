import AppKit
import AVFoundation
import UniformTypeIdentifiers

private final class CaptionPanel: NSPanel {
    var makeMenu: (() -> NSMenu)?
    override var canBecomeKey: Bool { true }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .rightMouseDown, let view = contentView, let menu = makeMenu?() {
            NSMenu.popUpContextMenu(menu, with: event, for: view)
            return
        }
        super.sendEvent(event)
    }
}

private final class CaptionTextView: NSTextView {
    override func mouseDown(with event: NSEvent) {
        guard let window else { return }
        window.performDrag(with: event)
    }
}

private struct CaptionLine {
    var original = ""
    var translation = ""
    var speaker: Int?
}

private enum Source: Equatable {
    case all, microphones, microphone(String), playback, player(String), browsers, tab

    var usesMicrophones: Bool {
        switch self {
        case .all, .microphones, .microphone: return true
        default: return false
        }
    }
}

@MainActor @available(macOS 14.2, *)
private final class CaptionApp: NSObject, NSApplicationDelegate, NSWindowDelegate {
    private let settings = UserDefaults.standard
    private let scroll = NSScrollView()
    private let text = CaptionTextView()
    private let panel = CaptionPanel(
        contentRect: NSRect(x: 100, y: 100, width: 900, height: 120),
        styleMask: [.borderless, .resizable], backing: .buffered, defer: false
    )
    private var engine: LocalEngine?
    private var pipeline: AudioPipeline?
    private var engineTask: Task<Void, Never>?
    private var sourceTask: Task<Void, Never>?
    private var sourceGeneration = 0
    private var refreshPlayback: Timer?
    private var microphones: [MicrophoneCapture] = []
    private var playback: PlaybackTap?
    private var currentIDs: [AudioObjectID]?
    private var source = Source.all
    private var lines: [Int: CaptionLine] = [:]
    private var status = ""
    private var adjusting = false
    private var language: String { settings.string(forKey: "language") ?? "en" }
    private var full: Bool { settings.bool(forKey: "full") }
    private var translations: Bool { settings.bool(forKey: "translations") }
    private var speakers: Bool { settings.bool(forKey: "speakers") }
    private var topmost: Bool { settings.bool(forKey: "topmost") }
    private var font: Double { settings.double(forKey: "font") }
    private var background: Int { settings.integer(forKey: "background") }
    private var opacity: Double { settings.double(forKey: "opacity") }
    private var heightKey: String { full ? "fullHeight" : translations ? "translatedHeight" : "compactHeight" }

    private func local(_ english: String, _ chinese: String) -> String { language == "zh-CN" ? chinese : english }

    func applicationDidFinishLaunching(_ notification: Notification) {
        settings.register(defaults: ["topmost": true, "speakers": true, "font": 29.0, "opacity": 0.92])
        panel.delegate = self
        panel.isOpaque = false
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.isMovableByWindowBackground = true
        panel.minSize = NSSize(width: 220, height: 48)
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.makeMenu = { [weak self] in self?.menu() ?? NSMenu() }
        scroll.drawsBackground = false
        scroll.autohidesScrollers = false
        scroll.scrollerStyle = .legacy
        text.isEditable = false
        text.isSelectable = false
        text.drawsBackground = false
        text.isHorizontallyResizable = false
        text.isVerticallyResizable = true
        text.autoresizingMask = [.width]
        text.textContainer?.widthTracksTextView = true
        text.textContainerInset = NSSize(width: 8, height: 5)
        scroll.documentView = text
        panel.contentView = scroll
        if let position = settings.string(forKey: "windowFrame"),
           NSScreen.screens.contains(where: { $0.visibleFrame.intersection(NSRectFromString(position)).width >= 100 }) {
            panel.setFrame(NSRectFromString(position), display: false)
        } else {
            panel.center()
            if let visible = NSScreen.main?.visibleFrame {
                panel.setFrameOrigin(NSPoint(x: panel.frame.minX, y: visible.minY + 56))
            }
        }
        applyAppearance(resize: true)
        panel.orderFrontRegardless()
        status = local("Loading local models…", "正在加载本地模型…")
        render()
        engineTask = Task { await startEngine() }
    }

    func applicationWillTerminate(_ notification: Notification) {
        engineTask?.cancel()
        sourceTask?.cancel()
        refreshPlayback?.invalidate()
        engine?.stop()
    }

    func windowDidMove(_ notification: Notification) {
        if !adjusting { settings.set(NSStringFromRect(panel.frame), forKey: "windowFrame") }
    }

    func windowDidResize(_ notification: Notification) {
        if !adjusting { settings.set(panel.frame.height, forKey: heightKey) }
        windowDidMove(notification)
    }

    private func applyAppearance(resize: Bool = false) {
        panel.level = topmost ? .floating : .normal
        panel.backgroundColor = [NSColor.black, .darkGray, .white][background]
            .withAlphaComponent(opacity)
        scroll.hasVerticalScroller = full
        scroll.horizontalScrollElasticity = .none
        scroll.verticalScrollElasticity = full ? .automatic : .none
        if resize {
            let naturalHeight = font * 1.28 * Double(full ? 10 : translations ? 6 : 3) + 12
            let customHeight = settings.double(forKey: heightKey)
            let height = customHeight > 0 ? customHeight : naturalHeight
            var frame = panel.frame
            frame.size.height = min(height, panel.screen?.visibleFrame.height ?? height)
            adjusting = true
            panel.setFrame(frame, display: true)
            adjusting = false
        }
        render()
    }

    private func render() {
        let base: NSColor = background == 2 ? .black : .white
        let translated: NSColor = background == 2 ? .systemTeal : .init(red: 0.57, green: 0.92, blue: 0.88, alpha: 1)
        let colors: [NSColor] = background == 2
            ? [.systemBlue, .systemPurple, .systemBrown, .systemPink]
            : [.systemCyan, .systemGreen, .systemYellow, .systemPink]
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        paragraph.lineBreakMode = .byWordWrapping
        let rendered = NSMutableAttributedString(string: "")
        func append(_ value: String, color: NSColor, size: Double) {
            if rendered.length > 0 { rendered.append(NSAttributedString(string: "\n")) }
            rendered.append(NSAttributedString(string: value, attributes: [
                .font: NSFont.systemFont(ofSize: size), .foregroundColor: color, .paragraphStyle: paragraph
            ]))
        }
        let keys = lines.keys.sorted()
        let visible = full ? ArraySlice(keys) : keys.suffix(max(3, Int(panel.frame.height / (font * 1.28)) / (translations ? 2 : 1)))
        for key in visible {
            guard let row = lines[key], !row.original.isEmpty else { continue }
            let color = speakers ? row.speaker.map { colors[($0 - 1 + colors.count) % colors.count] } : nil
            append(row.original, color: color ?? base, size: font)
            if translations && !row.translation.isEmpty { append(row.translation, color: color ?? translated, size: font * 0.94) }
        }
        if rendered.length == 0 && !status.isEmpty { append(status, color: base, size: font * 0.72) }
        let follows = !full || scroll.contentView.bounds.maxY >= text.bounds.maxY - font * 2
        text.textStorage?.setAttributedString(rendered)
        if follows { text.scrollRangeToVisible(NSRange(location: rendered.length, length: 0)) }
    }

    private func startEngine() async {
        do {
            let service = try LocalEngine(resources: Bundle.main.resourceURL!)
            engine = service
            _ = try await service.waitUntilReady()
            status = ""
            await configureCapture()
            var sequence = 0
            while !Task.isCancelled {
                let events = try await service.captions(after: sequence)
                guard let last = events.last else { continue }
                sequence = last.id
                for event in events {
                    if event.remove == true {
                        lines.removeValue(forKey: event.line)
                        continue
                    }
                    var line = lines[event.line] ?? CaptionLine()
                    if let original = event.original { line.original = original; line.speaker = event.speaker }
                    if event.clearTranslation == true { line.translation = "" }
                    if let translation = event.translation { line.translation = translation }
                    lines[event.line] = line
                }
                if lines.count > 500 { lines.keys.sorted().prefix(lines.count - 500).forEach { lines.removeValue(forKey: $0) } }
                render()
            }
        } catch is CancellationError {
            return
        } catch {
            status = local("Could not start the local caption engine.", "无法启动本地字幕引擎。")
            render()
        }
    }

    private func choose(_ value: Source) {
        source = value
        sourceTask?.cancel()
        sourceTask = Task { await configureCapture() }
    }

    private func configureCapture() async {
        guard let engine else { return }
        sourceGeneration += 1
        let generation = sourceGeneration
        let selected = source
        refreshPlayback?.invalidate()
        microphones.removeAll()
        playback = nil
        currentIDs = nil
        let previous = pipeline
        pipeline = nil
        await previous?.stop()
        guard sourceGeneration == generation, !Task.isCancelled else { return }
        _ = try? await engine.request("tab-control?enabled=0", post: true)
        _ = try? await engine.request("speaker-control?enabled=\(speakers ? 1 : 0)", post: true)
        guard sourceGeneration == generation, !Task.isCancelled else { return }
        status = ""
        if selected == .tab {
            openTabPermission(engine.address.appendingPathComponent("tab"))
            return
        }
        let active = AudioPipeline(engine: engine)
        pipeline = active
        if selected.usesMicrophones {
            let permitted = await AVCaptureDevice.requestAccess(for: .audio)
            guard sourceGeneration == generation, !Task.isCancelled else { return }
            if permitted {
                for device in AVCaptureDevice.devices(for: .audio) {
                    let id = device.uniqueID
                    if case .microphone(let required) = selected, id != required { continue }
                    if let capture = try? MicrophoneCapture(device: device, receive: { active.receive($0, from: id) }) {
                        microphones.append(capture)
                    }
                }
                if microphones.isEmpty { status = local("No microphone is available.", "没有可用的麦克风。") }
            } else {
                status = local("Microphone permission is required.", "需要麦克风授权。")
            }
        }
        updatePlayback(active, source: selected)
        refreshPlayback = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self, weak active] _ in
            Task { @MainActor in
                guard let self, let active, self.sourceGeneration == generation else { return }
                self.updatePlayback(active, source: selected)
            }
        }
        render()
    }

    private func updatePlayback(_ active: AudioPipeline, source: Source) {
        let processes = ProcessAudio.list()
        let ids: [AudioObjectID]
        let global: Bool
        switch source {
        case .all:
            ids = []
            global = true
        case .playback:
            ids = processes.filter(\.isBrowser).map(\.object).sorted()
            global = true
        case .player(let identifier):
            ids = processes.filter { $0.belongs(to: identifier) }.map(\.object).sorted()
            global = false
        case .browsers:
            ids = processes.filter(\.isBrowser).map(\.object).sorted()
            global = false
        default: return
        }
        if currentIDs == ids { return }
        playback = nil
        currentIDs = ids
        guard global || !ids.isEmpty else {
            status = local("Waiting for playback…", "正在等待播放…")
            render()
            return
        }
        do {
            playback = try PlaybackTap(ids: ids, global: global) { active.receive($0, from: "playback") }
            if !source.usesMicrophones || !microphones.isEmpty { status = "" }
        } catch {
            status = local("System audio capture is unavailable. Check audio recording permission.",
                           "无法捕获系统音频，请检查系统录音权限。")
        }
        render()
    }

    private func openTabPermission(_ address: URL) {
        let workspace = NSWorkspace.shared
        if let browser = ["com.microsoft.edgemac", "com.google.Chrome"].compactMap({
            workspace.urlForApplication(withBundleIdentifier: $0)
        }).first {
            workspace.open([address], withApplicationAt: browser,
                           configuration: NSWorkspace.OpenConfiguration(), completionHandler: nil)
        } else {
            workspace.open(address)
        }
    }

    @objc private func performMenuAction(_ item: NSMenuItem) {
        (item.representedObject as? MenuAction)?.run()
    }

    private func add(_ title: String, to menu: NSMenu, checked: Bool = false, _ perform: @escaping () -> Void) {
        let item = NSMenuItem(title: title, action: #selector(performMenuAction), keyEquivalent: "")
        item.target = self
        item.representedObject = MenuAction(run: perform)
        item.state = checked ? .on : .off
        menu.addItem(item)
    }

    private func submenu(_ title: String, in menu: NSMenu) -> NSMenu {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        let children = NSMenu(title: title)
        item.submenu = children
        menu.addItem(item)
        return children
    }

    private func menu() -> NSMenu {
        let menu = NSMenu()
        let sources = submenu(local("Audio source", "音源"), in: menu)
        add(local("All audio", "全部音源"), to: sources, checked: source == .all) { self.choose(.all) }
        let mics = submenu(local("Microphones", "麦克风"), in: sources)
        add(local("All microphones", "全部麦克风"), to: mics, checked: source == .microphones) { self.choose(.microphones) }
        for mic in AVCaptureDevice.devices(for: .audio) {
            let selected = Source.microphone(mic.uniqueID)
            add(mic.localizedName, to: mics, checked: source == selected) { self.choose(selected) }
        }
        let players = submenu(local("Playback apps", "本地播放软件"), in: sources)
        add(local("All playback apps", "全部本地播放软件"), to: players, checked: source == .playback) { self.choose(.playback) }
        for app in NSWorkspace.shared.runningApplications where app.activationPolicy == .regular {
            guard let identifier = app.bundleIdentifier, let name = app.localizedName,
                  !ProcessAudio.browsers.contains(where: { identifier == $0 || identifier.hasPrefix($0 + ".") }),
                  app.processIdentifier != ProcessInfo.processInfo.processIdentifier else { continue }
            let selected = Source.player(identifier)
            add(name, to: players, checked: source == selected) { self.choose(selected) }
        }
        add(local("All browser tabs", "全部网页"), to: sources, checked: source == .browsers) { self.choose(.browsers) }
        add(local("One browser tab…", "单个网页…"), to: sources, checked: source == .tab) { self.choose(.tab) }
        let mode = submenu(local("Display mode", "显示模式"), in: menu)
        add(local("Compact", "精简"), to: mode, checked: !full) { self.settings.set(false, forKey: "full"); self.applyAppearance(resize: true) }
        add(local("Full transcript", "全文"), to: mode, checked: full) { self.settings.set(true, forKey: "full"); self.applyAppearance(resize: true) }
        add(local("Show translation", "显示译文"), to: menu, checked: translations) {
            self.settings.set(!self.translations, forKey: "translations")
            self.applyAppearance(resize: true)
        }
        add(local("Always on top", "始终置顶"), to: menu, checked: topmost) {
            self.settings.set(!self.topmost, forKey: "topmost")
            self.applyAppearance()
        }
        add(local("Distinguish speakers", "区分说话人"), to: menu, checked: speakers) {
            self.settings.set(!self.speakers, forKey: "speakers")
            self.render()
            Task { _ = try? await self.engine?.request("speaker-control?enabled=\(self.speakers ? 1 : 0)", post: true) }
        }
        let fonts = submenu(local("Font size", "字号"), in: menu)
        for size in [18.0, 23, 29, 36, 44, 54] {
            add(String(Int(size)), to: fonts, checked: font == size) {
                self.settings.set(size, forKey: "font")
                self.applyAppearance(resize: true)
            }
        }
        let backgrounds = submenu(local("Background", "背景"), in: menu)
        for (index, title) in [local("Black", "黑色"), local("Gray", "灰色"), local("White", "白色")].enumerated() {
            add(title, to: backgrounds, checked: background == index) {
                self.settings.set(index, forKey: "background")
                self.applyAppearance()
            }
        }
        let opacityMenu = submenu(local("Opacity", "透明度"), in: menu)
        let control = NSMenuItem()
        let slider = NSSlider(value: opacity, minValue: 0, maxValue: 1, target: self, action: #selector(slideOpacity(_:)))
        slider.frame = NSRect(x: 16, y: 5, width: 138, height: 22)
        slider.isContinuous = true
        let sliderContainer = NSView(frame: NSRect(x: 0, y: 0, width: 170, height: 32))
        sliderContainer.addSubview(slider)
        control.view = sliderContainer
        opacityMenu.addItem(control)
        let languages = submenu(local("Language", "语言"), in: menu)
        for (key, name) in [("en", "English"), ("zh-CN", "简体中文")] {
            add(name, to: languages, checked: language == key) { self.settings.set(key, forKey: "language") }
        }
        add(local("Save transcript…", "保存字幕…"), to: menu) { self.save() }
        menu.addItem(.separator())
        add(local("Quit", "关闭"), to: menu) { NSApp.terminate(nil) }
        return menu
    }

    @objc private func slideOpacity(_ slider: NSSlider) {
        settings.set(slider.doubleValue, forKey: "opacity")
        applyAppearance()
    }

    private func save() {
        let save = NSSavePanel()
        save.allowedContentTypes = [.plainText]
        save.nameFieldStringValue = "VoiceBridge.txt"
        let content = lines.keys.sorted().compactMap { lines[$0] }.map {
            [$0.original, $0.translation].filter { !$0.isEmpty }.joined(separator: "\n")
        }.joined(separator: "\n\n")
        save.begin { [weak self] result in
            guard result == .OK, let url = save.url else { return }
            do { try content.write(to: url, atomically: true, encoding: .utf8) }
            catch {
                let alert = NSAlert(error: error)
                alert.messageText = self?.local("Could not save the transcript.", "无法保存字幕。") ?? error.localizedDescription
                alert.runModal()
            }
        }
    }
}

private final class MenuAction: NSObject {
    let run: () -> Void
    init(run: @escaping () -> Void) { self.run = run }
}

if #available(macOS 14.2, *) {
    let application = NSApplication.shared
    let delegate = CaptionApp()
    application.delegate = delegate
    application.setActivationPolicy(.accessory)
    application.run()
}
