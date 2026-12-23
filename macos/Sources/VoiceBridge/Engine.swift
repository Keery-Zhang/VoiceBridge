import Foundation
import Network

struct CaptionEvent: Decodable {
    let id: Int
    let line: Int
    let original: String?
    let translation: String?
    let speaker: Int?
    let remove: Bool?
    let clearTranslation: Bool?
}

struct EngineStatus: Decodable {
    let phase: String
    let previewAvailable: Bool
}

enum EngineFailure: LocalizedError {
    case startup, invalidResponse

    var errorDescription: String? {
        switch self {
        case .startup: return "The local caption models could not start."
        case .invalidResponse: return "The local caption service did not accept the request."
        }
    }
}

private func localPort() throws -> Int {
    let options = NWParameters.tcp
    options.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
    let listener = try NWListener(using: options)
    let group = DispatchGroup()
    group.enter()
    listener.stateUpdateHandler = { state in
        switch state {
        case .ready, .failed: group.leave()
        default: break
        }
    }
    listener.newConnectionHandler = { $0.cancel() }
    listener.start(queue: DispatchQueue(label: "voicebridge.port"))
    defer { listener.cancel() }
    guard group.wait(timeout: .now() + 3) == .success, let port = listener.port else { throw EngineFailure.startup }
    return Int(port.rawValue)
}

final class LocalEngine {
    let address: URL
    private let children: [Process]
    private let session: URLSession

    init(resources: URL) throws {
        let main = try localPort()
        var preview = try localPort()
        while preview == main { preview = try localPort() }
        address = URL(string: "http://127.0.0.1:\(main)")!
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 12
        config.httpShouldSetCookies = false
        session = URLSession(configuration: config)
        let environment = ProcessInfo.processInfo.environment.merging([
            "CAPTION_PORT": String(main), "CAPTION_SPEAKER_PORT": String(preview),
            "CAPTION_SPEAKER_TOKEN": UUID().uuidString
        ]) { _, setting in setting }
        func start(_ script: String) throws -> Process {
            let process = Process()
            process.executableURL = resources.appendingPathComponent("node")
            process.currentDirectoryURL = resources.appendingPathComponent("engine")
            process.arguments = [script]
            process.environment = environment
            try process.run()
            return process
        }
        let worker = try start("speaker-worker.mjs")
        do {
            children = [worker, try start("server.mjs")]
        } catch {
            worker.terminate()
            throw error
        }
    }

    deinit { stop() }

    func stop() {
        session.invalidateAndCancel()
        children.filter(\.isRunning).forEach { $0.terminate() }
    }

    func waitUntilReady() async throws -> EngineStatus {
        for _ in 0..<240 {
            try Task.checkCancellation()
            guard children.allSatisfy(\.isRunning) else { throw EngineFailure.startup }
            if let data = try? await request("status"),
               let status = try? JSONDecoder().decode(EngineStatus.self, from: data) {
                if status.phase == "ready" { return status }
                if status.phase == "failed" { throw EngineFailure.startup }
            }
            try await Task.sleep(for: .milliseconds(250))
        }
        throw EngineFailure.startup
    }

    func captions(after: Int) async throws -> [CaptionEvent] {
        try await JSONDecoder().decode([CaptionEvent].self, from: request("caption-events?after=\(after)"))
    }

    @discardableResult
    func request(_ path: String, post: Bool = false, samples: [Float]? = nil) async throws -> Data {
        var request = URLRequest(url: URL(string: path, relativeTo: address)!)
        if post {
            request.httpMethod = "POST"
            request.setValue(address.absoluteString, forHTTPHeaderField: "Origin")
        }
        if let samples {
            request.httpBody = samples.withUnsafeBytes { Data($0) }
            request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        }
        let (data, response) = try await session.data(for: request)
        guard let response = response as? HTTPURLResponse, (200..<300).contains(response.statusCode) else {
            throw EngineFailure.invalidResponse
        }
        return data
    }
}

final class AudioPipeline {
    private let queue = DispatchQueue(label: "voicebridge.audio")
    private let clock: DispatchSourceTimer
    private let engine: LocalEngine
    private var pending: [String: [Float]] = [:]
    private var segment: [Float] = []
    private var preRoll: [Float] = []
    private var silence = 0
    private var offset = 0
    private var sequence = 1
    private var previewTask: Task<Void, Never>?
    private var recognitionTask: Task<Void, Never>?
    private var previewActive = false
    private var recognitionQueue: [(String, [Float])] = []
    private var active = true

    init(engine: LocalEngine) {
        self.engine = engine
        clock = DispatchSource.makeTimerSource(queue: queue)
        clock.schedule(deadline: .now() + .milliseconds(20), repeating: .milliseconds(20))
        clock.setEventHandler { [weak self] in self?.tick() }
        clock.resume()
    }

    func receive(_ samples: [Float], from source: String) {
        guard !samples.isEmpty else { return }
        queue.async {
            guard self.active else { return }
            self.pending[source, default: []].append(contentsOf: samples)
            if let count = self.pending[source]?.count, count > 4800 {
                self.pending[source]?.removeFirst(count - 4800)
            }
        }
    }

    func stop() async {
        let jobs: [Task<Void, Never>] = await withCheckedContinuation { continuation in
            queue.async {
                self.active = false
                self.clock.cancel()
                self.previewTask?.cancel()
                self.recognitionTask?.cancel()
                continuation.resume(returning: [self.previewTask, self.recognitionTask].compactMap { $0 })
            }
        }
        for job in jobs { await job.value }
    }

    private func tick() {
        let length = 320
        var mix = [Float](repeating: 0, count: length)
        var contributors: Float = 0
        for source in Array(pending.keys) where (pending[source]?.count ?? 0) >= length {
            let block = pending[source]!.prefix(length)
            if block.contains(where: { abs($0) > 0.002 }) {
                contributors += 1
                for (index, value) in block.enumerated() { mix[index] += value }
            }
            pending[source]?.removeFirst(length)
        }
        if contributors > 1 { mix = mix.map { $0 / contributors } }
        let voiced = mix.reduce(0) { $0 + $1 * $1 } > Float(length) * 0.004 * 0.004
        if segment.isEmpty && !voiced {
            preRoll = Array((preRoll + mix).suffix(1920))
            return
        }
        if segment.isEmpty {
            segment = preRoll
            preRoll.removeAll(keepingCapacity: true)
        }
        silence = voiced ? 0 : silence + length
        segment.append(contentsOf: mix)
        if silence >= 4480 || segment.count >= 56000 {
            if segment.count >= 5600 {
                let route = "caption?seq=\(sequence)&limit=\(silence < 4480 ? 1 : 0)"
                recognitionQueue.append((route, segment))
                if recognitionQueue.count > 4 { recognitionQueue.removeFirst() }
                recognizeNext()
                sequence += 1
            }
            segment.removeAll(keepingCapacity: true)
            silence = 0
            offset = 0
        } else if !previewActive && segment.count - offset >= 2880 {
            let end = min(segment.count, offset + 7680)
            let samples = Array(segment[offset..<end])
            let route = "caption-preview?seq=\(sequence)&offset=\(offset)"
            offset = end
            previewActive = true
            previewTask = Task {
                _ = try? await engine.request(route, post: true, samples: samples)
                queue.async { self.previewActive = false }
            }
        }
    }

    private func recognizeNext() {
        guard active, recognitionTask == nil, !recognitionQueue.isEmpty else { return }
        let (path, samples) = recognitionQueue.removeFirst()
        recognitionTask = Task {
            _ = try? await engine.request(path, post: true, samples: samples)
            queue.async {
                self.recognitionTask = nil
                self.recognizeNext()
            }
        }
    }
}
