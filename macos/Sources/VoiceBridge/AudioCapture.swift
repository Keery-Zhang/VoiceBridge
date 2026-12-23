import AppKit
import AVFoundation
import CoreAudio
import Foundation

struct ProcessAudio {
    let object: AudioObjectID
    let pid: pid_t
    let bundle: String

    static let browsers = [
        "com.apple.Safari", "com.google.Chrome", "com.microsoft.edgemac",
        "org.mozilla.firefox", "com.brave.Browser", "company.thebrowser.Browser",
        "com.operasoftware.Opera", "com.vivaldi.Vivaldi", "com.duckduckgo.macos.browser"
    ]

    var isBrowser: Bool { Self.browsers.contains(where: belongs(to:)) }

    func belongs(to identifier: String) -> Bool {
        bundle == identifier || bundle.hasPrefix(identifier + ".")
    }

    @available(macOS 14.2, *)
    static func list() -> [ProcessAudio] {
        let system = AudioObjectID(kAudioObjectSystemObject)
        var address = address(kAudioHardwarePropertyProcessObjectList)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr,
              size >= MemoryLayout<AudioObjectID>.stride else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.stride)
        let status = ids.withUnsafeMutableBytes {
            AudioObjectGetPropertyData(system, &address, 0, nil, &size, $0.baseAddress!)
        }
        guard status == noErr else { return [] }
        return ids.prefix(Int(size) / MemoryLayout<AudioObjectID>.stride).compactMap { id in
            var pid: pid_t = 0
            var pidSize = UInt32(MemoryLayout<pid_t>.size)
            var pidAddress = Self.address(kAudioProcessPropertyPID)
            guard AudioObjectGetPropertyData(id, &pidAddress, 0, nil, &pidSize, &pid) == noErr,
                  pid != ProcessInfo.processInfo.processIdentifier else { return nil }
            var bundle: Unmanaged<CFString>?
            var bundleSize = UInt32(MemoryLayout.size(ofValue: bundle))
            var bundleAddress = Self.address(kAudioProcessPropertyBundleID)
            _ = AudioObjectGetPropertyData(id, &bundleAddress, 0, nil, &bundleSize, &bundle)
            let name = bundle.map { $0.takeRetainedValue() as String }
            return ProcessAudio(object: id, pid: pid,
                                bundle: name ?? NSRunningApplication(processIdentifier: pid)?.bundleIdentifier ?? "")
        }
    }

    static func address(_ selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                   mElement: kAudioObjectPropertyElementMain)
    }
}

enum CaptureFailure: LocalizedError {
    case audio(OSStatus), format, microphone

    var errorDescription: String? {
        switch self {
        case .audio(let code): return "macOS audio capture failed (\(code))."
        case .format: return "The audio device uses an unsupported format."
        case .microphone: return "The selected microphone is unavailable."
        }
    }
}

final class AudioResampler {
    private let outputFormat = AVAudioFormat(standardFormatWithSampleRate: 16000, channels: 1)!
    private var converter: AVAudioConverter?

    func convert(_ pcm: AVAudioPCMBuffer) -> [Float] {
        if converter?.inputFormat != pcm.format {
            converter = AVAudioConverter(from: pcm.format, to: outputFormat)
        }
        guard let converter,
              let output = AVAudioPCMBuffer(
                pcmFormat: outputFormat,
                frameCapacity: AVAudioFrameCount(ceil(Double(pcm.frameLength) * 16000 / pcm.format.sampleRate)) + 64
              ) else { return [] }
        var provided = false
        var failure: NSError?
        let status = converter.convert(to: output, error: &failure) { _, inputStatus in
            inputStatus.pointee = provided ? .noDataNow : .haveData
            defer { provided = true }
            return provided ? nil : pcm
        }
        guard status != .error, let channel = output.floatChannelData?[0] else { return [] }
        return Array(UnsafeBufferPointer(start: channel, count: Int(output.frameLength)))
    }
}

@available(macOS 14.2, *)
final class PlaybackTap {
    private let queue = DispatchQueue(label: "voicebridge.playback")
    private let converter = AudioResampler()
    private var tap = AudioObjectID(kAudioObjectUnknown)
    private var device = AudioObjectID(kAudioObjectUnknown)
    private var callback: AudioDeviceIOProcID?

    init(ids: [AudioObjectID], global: Bool, receive: @escaping ([Float]) -> Void) throws {
        let description = global
            ? CATapDescription(monoGlobalTapButExcludeProcesses: ids)
            : CATapDescription(monoMixdownOfProcesses: ids)
        description.name = "VoiceBridge Playback"
        description.isPrivate = true
        description.muteBehavior = .unmuted
        do {
            try check(AudioHardwareCreateProcessTap(description, &tap))
            var address = ProcessAudio.address(kAudioTapPropertyFormat)
            var streamFormat = AudioStreamBasicDescription()
            var size = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
            try check(AudioObjectGetPropertyData(tap, &address, 0, nil, &size, &streamFormat))
            guard let format = AVAudioFormat(streamDescription: &streamFormat) else { throw CaptureFailure.format }
            let aggregate: [String: Any] = [
                kAudioAggregateDeviceNameKey: "VoiceBridge Playback",
                kAudioAggregateDeviceUIDKey: UUID().uuidString,
                kAudioAggregateDeviceIsPrivateKey: true,
                kAudioAggregateDeviceTapAutoStartKey: true,
                kAudioAggregateDeviceTapListKey: [[
                    kAudioSubTapUIDKey: description.uuid.uuidString,
                    kAudioSubTapDriftCompensationKey: true
                ]]
            ]
            try check(AudioHardwareCreateAggregateDevice(aggregate as CFDictionary, &device))
            let resampler = converter
            try check(AudioDeviceCreateIOProcIDWithBlock(&callback, device, queue) { _, input, _, _, _ in
                guard let pcm = AVAudioPCMBuffer(pcmFormat: format, bufferListNoCopy: input, deallocator: nil) else { return }
                receive(resampler.convert(pcm))
            })
            guard let callback else { throw CaptureFailure.format }
            try check(AudioDeviceStart(device, callback))
        } catch {
            stop()
            throw error
        }
    }

    private func check(_ status: OSStatus) throws {
        if status != noErr { throw CaptureFailure.audio(status) }
    }

    private func stop() {
        if let callback {
            AudioDeviceStop(device, callback)
            AudioDeviceDestroyIOProcID(device, callback)
            self.callback = nil
        }
        if device != kAudioObjectUnknown {
            AudioHardwareDestroyAggregateDevice(device)
            device = kAudioObjectUnknown
        }
        if tap != kAudioObjectUnknown {
            AudioHardwareDestroyProcessTap(tap)
            tap = kAudioObjectUnknown
        }
    }

    deinit { stop() }
}

final class MicrophoneCapture: NSObject, AVCaptureAudioDataOutputSampleBufferDelegate {
    private let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "voicebridge.microphone")
    private let resampler = AudioResampler()
    private let receive: ([Float]) -> Void

    init(device: AVCaptureDevice, receive: @escaping ([Float]) -> Void) throws {
        self.receive = receive
        super.init()
        let input = try AVCaptureDeviceInput(device: device)
        let output = AVCaptureAudioDataOutput()
        guard session.canAddInput(input), session.canAddOutput(output) else { throw CaptureFailure.microphone }
        session.addInput(input)
        session.addOutput(output)
        output.setSampleBufferDelegate(self, queue: queue)
        session.startRunning()
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sample: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard let description = CMSampleBufferGetFormatDescription(sample),
              let format = AVAudioFormat(cmAudioFormatDescription: description),
              let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(sample.numSamples))
        else { return }
        buffer.frameLength = buffer.frameCapacity
        guard CMSampleBufferCopyPCMDataIntoAudioBufferList(sample, at: 0, frameCount: Int32(buffer.frameLength),
                                                           into: buffer.mutableAudioBufferList) == noErr else { return }
        receive(resampler.convert(buffer))
    }

    deinit { session.stopRunning() }
}
