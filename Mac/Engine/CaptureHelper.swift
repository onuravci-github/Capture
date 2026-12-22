// capture-helper: the recording engine of Capture for Mac (ScreenCaptureKit + AVFoundation).
//
// The C# app starts this program once and talks to it over stdin/stdout, one JSON object per line. See PROTOCOL.md next to
// this file. It is a separate program so that a problem in a recording can't take the app down, and because these frameworks
// are far simpler to use from Swift than from C#. macOS counts it as part of Capture.app, so the permissions are the app's.
//
// Build (package.sh and the GitHub Mac job do this):
//   swiftc -O -swift-version 5 -parse-as-library -target arm64-apple-macos14.0 CaptureHelper.swift -o capture-helper
// Test without any permission (generated pictures and sound only):  capture-helper --selftest <empty folder>

import AppKit
import AVFoundation
import CoreImage
import CoreMedia
import ScreenCaptureKit

// MARK: - Errors, output, waiting

/// `code` is what the app reacts to; `message` is only for the log and the details line.
struct Failure: Error {
    let code: String
    let message: String
    init(_ code: String, _ message: String) { self.code = code; self.message = message }

    static func from(_ error: Error) -> Failure {
        if let f = error as? Failure { return f }
        let e = error as NSError
        // SCStreamError.userDeclined: Screen Recording is switched off for Capture
        if e.domain == SCStreamErrorDomain && e.code == -3801 { return Failure("noScreenPermission", e.localizedDescription) }
        return Failure("failed", "\(e.localizedDescription) (\(e.domain) \(e.code))")
    }
}

enum Output {
    private static let lock = NSLock()
    static func send(_ object: [String: Any]) {
        guard var line = try? JSONSerialization.data(withJSONObject: object) else { return }
        line.append(10)
        lock.lock(); defer { lock.unlock() }
        try? FileHandle.standardOutput.write(contentsOf: line)
    }
    /// Goes to stderr, which the app copies into its log.
    static func log(_ text: String) {
        try? FileHandle.standardError.write(contentsOf: Data((text + "\n").utf8))
    }
}

final class Box<T>: @unchecked Sendable { var value: T?; var error: Error? }

/// Waits for an API with a completion handler. Only used on the command queue, never on the main thread or a sample queue.
func waitFor<T>(_ seconds: Double, _ call: (@escaping @Sendable (T?, Error?) -> Void) -> Void) throws -> T {
    let box = Box<T>()
    let done = DispatchSemaphore(value: 0)
    call { value, error in box.value = value; box.error = error; done.signal() }
    guard done.wait(timeout: .now() + seconds) == .success else { throw Failure("timeout", "macOS did not answer in time") }
    if let error = box.error { throw error }
    guard let value = box.value else { throw Failure("failed", "macOS returned nothing") }
    return value
}

func waitForDone(_ seconds: Double, _ call: (@escaping @Sendable (Error?) -> Void) -> Void) throws {
    let _: Bool = try waitFor(seconds) { finished in call { error in finished(error == nil, error) } }
}

/// The parameters of one request, with safe defaults.
struct Request {
    let raw: [String: Any]
    func int(_ key: String, _ fallback: Int = 0) -> Int { (raw[key] as? NSNumber)?.intValue ?? fallback }
    func bool(_ key: String) -> Bool { (raw[key] as? NSNumber)?.boolValue ?? false }
    func text(_ key: String) -> String { raw[key] as? String ?? "" }
    func numbers(_ key: String) -> [Double] { (raw[key] as? [NSNumber])?.map { $0.doubleValue } ?? [] }
}

// MARK: - What can be captured

enum Screens {
    static func content() throws -> SCShareableContent {
        try waitFor(15) { finished in
            SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: false) { finished($0, $1) }
        }
    }

    /// Pixels per point (2 on a Retina display).
    static func scale(_ id: CGDirectDisplayID) -> CGFloat {
        guard let mode = CGDisplayCopyDisplayMode(id), mode.width > 0 else { return 1 }
        return CGFloat(mode.pixelWidth) / CGFloat(mode.width)
    }

    /// Everything on one display except Capture's own windows (indicator, countdown, area frame, notifications).
    static func filter(_ display: SCDisplay, in content: SCShareableContent, hiding pid: Int) -> SCContentFilter {
        let own = content.applications.filter { Int($0.processID) == pid }
        return SCContentFilter(display: display, excludingApplications: own, exceptingWindows: [])
    }

    /// Normal windows of other apps, the front one first.
    static func windows(hiding pid: Int) throws -> [[String: Any]] {
        let content = try content()
        var order: [CGWindowID: Int] = [:]
        let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
        if let list = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] {
            for (index, info) in list.enumerated() {
                if let number = info[kCGWindowNumber as String] as? NSNumber { order[number.uint32Value] = index }
            }
        }
        let shown = content.windows.filter { window in
            guard window.isOnScreen, window.windowLayer == 0, order[window.windowID] != nil,
                  window.frame.width >= 64, window.frame.height >= 64,
                  let app = window.owningApplication, Int(app.processID) != pid, !app.applicationName.isEmpty else { return false }
            return true
        }
        return shown.sorted { (order[$0.windowID] ?? 0) < (order[$1.windowID] ?? 0) }.map { window in
            ["id": Int(window.windowID), "app": window.owningApplication?.applicationName ?? "", "title": window.title ?? "",
             "x": Double(window.frame.minX), "y": Double(window.frame.minY), "w": Double(window.frame.width), "h": Double(window.frame.height)]
        }
    }

    static func microphones() -> [[String: Any]] {
        let found = AVCaptureDevice.DiscoverySession(deviceTypes: [.microphone, .external], mediaType: .audio, position: .unspecified)
        return found.devices.map { ["id": $0.uniqueID, "name": $0.localizedName] }
    }
}

enum Permissions {
    static func state() -> [String: Any] {
        let mic: String
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized: mic = "granted"
        case .notDetermined: mic = "ask"
        default: mic = "denied"
        }
        return ["screen": CGPreflightScreenCaptureAccess(), "mic": mic]
    }

    /// Shows macOS' own question the first time; later it only answers.
    static func askMicrophone() {
        let done = DispatchSemaphore(value: 0)
        AVCaptureDevice.requestAccess(for: .audio) { _ in done.signal() }
        _ = done.wait(timeout: .now() + 120)
    }
}

// MARK: - Screenshots

enum Shot {
    /// Every display at the same moment, as raw BGRA files (much faster than PNG; the app deletes them after loading).
    static func take(into folder: String, cursor: Bool, hiding pid: Int) throws -> [[String: Any]] {
        let content = try Screens.content()
        guard !content.displays.isEmpty else { throw Failure("noDisplay", "No display found") }
        let lock = NSLock()
        var images: [[String: Any]] = []
        var problem: Error?
        DispatchQueue.concurrentPerform(iterations: content.displays.count) { index in
            do {
                let display = content.displays[index]
                let scale = Screens.scale(display.displayID)
                let config = SCStreamConfiguration()
                config.width = Int((display.frame.width * scale).rounded())
                config.height = Int((display.frame.height * scale).rounded())
                config.showsCursor = cursor
                config.pixelFormat = kCVPixelFormatType_32BGRA
                config.colorSpaceName = CGColorSpace.sRGB
                config.captureResolution = .best
                let filter = Screens.filter(display, in: content, hiding: pid)
                let image: CGImage = try waitFor(10) { finished in
                    SCScreenshotManager.captureImage(contentFilter: filter, configuration: config) { finished($0, $1) }
                }
                let file = (folder as NSString).appendingPathComponent("display-\(display.displayID).bgra")
                try write(image, to: file)
                lock.lock(); defer { lock.unlock() }
                images.append(["display": Int(display.displayID), "file": file, "width": image.width, "height": image.height,
                               "x": Double(display.frame.minX), "y": Double(display.frame.minY),
                               "w": Double(display.frame.width), "h": Double(display.frame.height)])
            } catch {
                lock.lock(); defer { lock.unlock() }
                problem = error
            }
        }
        if images.isEmpty, let problem = problem { throw problem }
        return images
    }

    static func write(_ image: CGImage, to file: String) throws {
        let info = CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let context = CGContext(data: nil, width: image.width, height: image.height, bitsPerComponent: 8,
                                      bytesPerRow: image.width * 4, space: space, bitmapInfo: info) else {
            throw Failure("failed", "No memory for the picture")
        }
        context.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
        guard let pixels = context.data else { throw Failure("failed", "No memory for the picture") }
        try Data(bytes: pixels, count: image.width * 4 * image.height).write(to: URL(fileURLWithPath: file))
    }
}

// MARK: - Sound

/// One sound source written to a .caf file. Buffers carry their time, so gaps (a device that paused) are filled with silence.
final class SoundTrack: @unchecked Sendable {
    let kind: String
    let url: URL
    private var file: AVAudioFile?
    private var format: AVAudioFormat?
    private var written: Int64 = 0
    private(set) var first: CMTime?
    private(set) var problem: String?
    private let lock = NSLock()

    init(kind: String, folder: String) {
        self.kind = kind
        url = URL(fileURLWithPath: folder).appendingPathComponent(kind + ".caf")
    }

    func append(_ sample: CMSampleBuffer, at time: CMTime) {
        guard sample.isValid, let description = sample.formatDescription else { return }
        let count = AVAudioFrameCount(CMSampleBufferGetNumSamples(sample))
        guard count > 0, let pcm = AVAudioPCMBuffer(pcmFormat: AVAudioFormat(cmAudioFormatDescription: description), frameCapacity: count) else { return }
        pcm.frameLength = count
        let status = CMSampleBufferCopyPCMDataIntoAudioBufferList(sample, at: 0, frameCount: Int32(count), into: pcm.mutableAudioBufferList)
        guard status == noErr else { problem = "sound data \(status)"; return }
        append(pcm, at: time)
    }

    func append(_ pcm: AVAudioPCMBuffer, at time: CMTime) {
        guard time.isNumeric else { return }
        lock.lock(); defer { lock.unlock() }
        do {
            if file == nil {
                guard first == nil else { return }   // already closed
                let settings: [String: Any] = [AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: pcm.format.sampleRate,
                                               AVNumberOfChannelsKey: Int(pcm.format.channelCount), AVLinearPCMBitDepthKey: 16,
                                               AVLinearPCMIsFloatKey: false, AVLinearPCMIsBigEndianKey: false, AVLinearPCMIsNonInterleaved: false]
                file = try AVAudioFile(forWriting: url, settings: settings, commonFormat: pcm.format.commonFormat, interleaved: pcm.format.isInterleaved)
                format = pcm.format
                first = time
            }
            // the device changed its format in the middle (another microphone was plugged in): can't go into the same file
            guard let first = first, let format = format, pcm.format == format else { problem = "format changed"; return }
            let expected = Int64(((time - first).seconds * format.sampleRate).rounded())
            var gap = expected - written
            if gap > Int64(format.sampleRate / 20) {
                while gap > 0 {
                    let part = AVAudioFrameCount(min(gap, Int64(format.sampleRate)))
                    guard let silence = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: part) else { break }
                    silence.frameLength = part
                    for buffer in UnsafeMutableAudioBufferListPointer(silence.mutableAudioBufferList) {
                        if let data = buffer.mData { memset(data, 0, Int(buffer.mDataByteSize)) }
                    }
                    try file?.write(from: silence)
                    written += Int64(part); gap -= Int64(part)
                }
            }
            try file?.write(from: pcm)
            written += Int64(pcm.frameLength)
        } catch {
            problem = error.localizedDescription
        }
    }

    /// Closes the file. Length in seconds, 0 if nothing arrived.
    func finish() -> Double {
        lock.lock(); defer { lock.unlock() }
        file = nil   // releasing it writes the header
        guard let rate = format?.sampleRate, rate > 0 else { return 0 }
        return Double(written) / rate
    }
}

// MARK: - Video

/// One captured display, area or window and where its picture goes in the video.
final class PictureSource {
    let place: CGRect            // pixels, origin at the top left
    var frames: [(buffer: CVPixelBuffer, time: CMTime)] = []
    init(place: CGRect) { self.place = place }
}

/// Writes H.264 with a constant frame rate: screens only send a picture when something changes, so the last one is repeated.
/// Everything here runs on `queue`.
final class VideoTrack: @unchecked Sendable {
    let url: URL
    let width: Int, height: Int, fps: Int
    let queue = DispatchQueue(label: "capture.video", qos: .userInteractive)
    let started = DispatchSemaphore(value: 0)
    private(set) var sources: [PictureSource]
    private(set) var origin: CMTime?
    private var next: Int64 = 0
    private let writer: AVAssetWriter
    private let input: AVAssetWriterInput
    private let adaptor: AVAssetWriterInputPixelBufferAdaptor
    private var timer: DispatchSourceTimer?
    private var end: CMTime?
    private var reported = false
    private let painter: CIContext?

    /// The H.264 encoders in Macs stop at 4096 × 2304 pixels; larger pictures are scaled down evenly.
    static func fit(_ size: CGSize) -> CGFloat {
        guard size.width > 0, size.height > 0 else { return 1 }
        return min(1, 4096 / max(size.width, size.height), (4096 * 2304 / (size.width * size.height)).squareRoot())
    }

    static func even(_ value: CGFloat) -> Int { max(2, Int(value.rounded()) / 2 * 2) }

    init(folder: String, width: Int, height: Int, fps: Int, kbps: Int, sources: [PictureSource]) throws {
        url = URL(fileURLWithPath: folder).appendingPathComponent("video.mov")
        self.width = width; self.height = height; self.fps = fps; self.sources = sources
        writer = try AVAssetWriter(outputURL: url, fileType: .mov)
        let compression: [String: Any] = [
            AVVideoAverageBitRateKey: max(500, kbps) * 1000,
            AVVideoExpectedSourceFrameRateKey: fps,
            AVVideoMaxKeyFrameIntervalKey: fps,          // a key frame every second: fast cutting starts there
            AVVideoAllowFrameReorderingKey: false,
            AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel,
        ]
        let settings: [String: Any] = [AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: width, AVVideoHeightKey: height,
                                       AVVideoCompressionPropertiesKey: compression]
        input = AVAssetWriterInput(mediaType: .video, outputSettings: settings)
        input.expectsMediaDataInRealTime = true
        // several displays are painted into one picture; a single source goes to the encoder untouched
        let several = sources.count > 1
        painter = several ? CIContext() : nil
        let attributes: [String: Any]? = several ? [
            kCVPixelBufferPixelFormatTypeKey as String: Int(kCVPixelFormatType_32BGRA),
            kCVPixelBufferWidthKey as String: width, kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any](),
        ] : nil
        adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: attributes)
        guard writer.canAdd(input) else { throw Failure("encoder", "The video encoder refused \(width)×\(height)") }
        writer.add(input)
        writer.movieFragmentInterval = CMTime(value: 10, timescale: 1)   // after a crash all but the last seconds are still there
        guard writer.startWriting() else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video encoder did not start") }
        writer.startSession(atSourceTime: .zero)
    }

    /// A new picture of one source (on `queue`).
    func offer(_ buffer: CVPixelBuffer, at time: CMTime, to index: Int) {
        let source = sources[index]
        source.frames.append((buffer, time))
        if source.frames.count > 5 { source.frames.removeFirst() }   // never keep all of the stream's buffers; the next picture comes a little early then
        if origin == nil && sources.allSatisfy({ !$0.frames.isEmpty }) {
            origin = sources.compactMap { $0.frames.last?.time }.max()
            let ticker = DispatchSource.makeTimerSource(flags: .strict, queue: queue)
            ticker.schedule(deadline: .now(), repeating: 1 / Double(fps), leeway: .milliseconds(1))
            ticker.setEventHandler { [weak self] in
                // a little behind the clock, so that every picture that belongs to a slot has arrived
                self?.write(until: CMClockGetTime(CMClockGetHostTimeClock()) - CMTime(value: 60, timescale: 1000))
            }
            ticker.resume()
            timer = ticker
            started.signal()
        }
    }

    private func write(until limit: CMTime) {
        guard let origin = origin else { return }
        if writer.status == .failed {   // a full disk…: say so at once, the app then saves what there is
            if !reported {
                reported = true
                Output.send(["event": "stopped", "code": "encoder", "message": writer.error?.localizedDescription ?? "The video encoder stopped"])
            }
            return
        }
        let half = CMTime(value: 1, timescale: CMTimeScale(fps * 2))
        while input.isReadyForMoreMediaData {   // if the encoder is busy, the missed slots follow on the next tick
            let slot = CMTime(value: next, timescale: CMTimeScale(fps))
            let time = origin + slot
            if time > limit { return }
            if let end = end, time > end { return }
            for source in sources {
                while source.frames.count > 1 && source.frames[1].time <= time + half { source.frames.removeFirst() }
            }
            guard let picture = painter == nil ? sources[0].frames[0].buffer : paint(), adaptor.append(picture, withPresentationTime: slot) else { return }
            next += 1
        }
    }

    private func paint() -> CVPixelBuffer? {
        guard let pool = adaptor.pixelBufferPool, let painter = painter, let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        var made: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &made)
        guard let output = made else { return nil }
        let full = CGRect(x: 0, y: 0, width: width, height: height)
        var picture = CIImage(color: .black).cropped(to: full)
        for source in sources {
            let image = CIImage(cvPixelBuffer: source.frames[0].buffer)
            // Core Image counts from the bottom left
            let move = CGAffineTransform(translationX: source.place.minX, y: CGFloat(height) - source.place.maxY)
            picture = image.transformed(by: move).composited(over: picture)
        }
        painter.render(picture, to: output, bounds: full, colorSpace: space)
        CVBufferSetAttachment(output, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(output, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_sRGB, .shouldPropagate)
        CVBufferSetAttachment(output, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
        return output
    }

    /// The user pressed stop: nothing later than this belongs to the recording, although closing the streams takes a moment.
    func stop(at time: CMTime) { queue.sync { end = time } }

    /// Writes everything up to `end` and closes the file. Returns the length in seconds.
    func finish(at end: CMTime) throws -> Double {
        queue.sync { timer?.cancel(); timer = nil }
        for _ in 0..<100 {   // up to 2 s for a busy encoder
            let complete: Bool = queue.sync {
                write(until: end)
                guard let origin = origin, writer.status == .writing else { return true }
                return origin + CMTime(value: next, timescale: CMTimeScale(fps)) > end
            }
            if complete { break }
            Thread.sleep(forTimeInterval: 0.02)
        }
        let frames: Int64 = queue.sync { sources.forEach { $0.frames.removeAll() }; return next }
        guard writer.status == .writing else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video encoder stopped") }
        input.markAsFinished()
        let done = DispatchSemaphore(value: 0)
        writer.finishWriting { done.signal() }
        guard done.wait(timeout: .now() + 30) == .success, writer.status == .completed else {
            throw Failure("encoder", writer.error?.localizedDescription ?? "The video file could not be finished")
        }
        return Double(frames) / Double(fps)
    }

    func cancel() {
        queue.sync { timer?.cancel(); timer = nil }
        if writer.status == .writing { writer.cancelWriting() }
    }
}

// MARK: - A recording

final class Recording: NSObject, SCStreamOutput, SCStreamDelegate, AVCaptureAudioDataOutputSampleBufferDelegate, @unchecked Sendable {
    private let folder: String
    private let pid: Int
    private var video: VideoTrack?
    private var pictures: [(stream: SCStream, display: SCDisplay?)] = []
    private var soundStream: SCStream?
    private var soundDisplay: SCDisplay?
    private var system: SoundTrack?
    private var microphone: SoundTrack?
    private var session: AVCaptureSession?
    private let soundQueue = DispatchQueue(label: "capture.sound", qos: .userInitiated)
    private let lock = NSLock()
    private var ended = false
    private var awake: NSObjectProtocol?

    private static var now: CMTime { CMClockGetTime(CMClockGetHostTimeClock()) }

    init(folder: String, pid: Int) { self.folder = folder; self.pid = pid }

    // ---- start

    func start(_ request: Request) throws -> [String: Any] {
        // no App Nap, and neither the Mac nor its display falls asleep in the middle of a recording
        let source = request.text("source")
        let options: ProcessInfo.ActivityOptions = source == "audio" ? [.userInitiated] : [.userInitiated, .latencyCritical, .idleDisplaySleepDisabled]
        awake = ProcessInfo.processInfo.beginActivity(options: options, reason: "Recording")
        var warnings: [[String: Any]] = []
        var content: SCShareableContent?
        if source != "audio" || request.bool("sys") {
            do {
                guard CGPreflightScreenCaptureAccess() else { throw Failure("noScreenPermission", "Screen Recording is off for Capture") }
                content = try Screens.content()
            } catch where source == "audio" && request.bool("mic") {
                // sound of the Mac needs the screen permission too; the microphone can still be recorded
                warnings.append(["what": "sys", "code": Failure.from(error).code, "message": Failure.from(error).message])
            }
        }

        // sound first: it is cut to the start of the video afterwards
        if request.bool("mic") {
            do { try startMicrophone(request.text("micId")) } catch {
                let f = Failure.from(error)
                warnings.append(["what": "mic", "code": f.code, "message": f.message])
            }
        }
        if request.bool("sys"), let content = content {
            do { try startSystemSound(content) } catch {
                let f = Failure.from(error)
                warnings.append(["what": "sys", "code": f.code, "message": f.message])
            }
        }
        if source == "audio" {
            guard microphone != nil || system != nil else {
                throw Failure(warnings.first?["code"] as? String ?? "noSource", warnings.first?["message"] as? String ?? "No sound source")
            }
        } else {
            guard let content = content else { throw Failure("failed", "No screen content") }
            try startVideo(request, source, content)
        }
        var hidden = true
        if let content = content { hidden = content.applications.contains { Int($0.processID) == pid } }
        // only needed if this program dies: the app can then still line up the files it finds
        var delays: [String: Any] = [:]
        if let origin = video?.origin {
            for track in [microphone, system].compactMap({ $0 }) { if let first = track.first { delays[track.kind] = (first - origin).seconds } }
        }
        return ["width": video?.width ?? 0, "height": video?.height ?? 0, "mic": microphone != nil, "sys": system != nil, "hidden": hidden,
                "delays": delays, "warnings": warnings]
    }

    private func startVideo(_ request: Request, _ source: String, _ content: SCShareableContent) throws {
        let fps = min(120, max(5, request.int("fps", 30)))
        let wanted = Set(request.numbers("displays").map { CGDirectDisplayID($0) })
        var jobs: [(filter: SCContentFilter, config: SCStreamConfiguration, display: SCDisplay?, place: CGRect)] = []
        var size = CGSize.zero

        func config(_ width: Int, _ height: Int, several: Bool) -> SCStreamConfiguration {
            let c = SCStreamConfiguration()
            c.width = width; c.height = height
            c.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(fps))
            c.queueDepth = 8
            c.showsCursor = request.bool("cursor")
            c.scalesToFit = true
            c.colorSpaceName = CGColorSpace.sRGB
            // one source: the encoder's own format, no conversion. Several: painted together in BGRA
            c.pixelFormat = several ? kCVPixelFormatType_32BGRA : kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
            if !several { c.colorMatrix = CGDisplayStream.yCbCrMatrix_ITU_R_709_2 }
            return c
        }

        if source == "window" {
            let id = CGWindowID(request.int("window"))
            guard let window = content.windows.first(where: { $0.windowID == id }) else { throw Failure("noWindow", "The window is gone") }
            let filter = SCContentFilter(desktopIndependentWindow: window)
            let scale = CGFloat(filter.pointPixelScale)
            size = CGSize(width: filter.contentRect.width * scale, height: filter.contentRect.height * scale)
            let k = VideoTrack.fit(size)
            let w = VideoTrack.even(size.width * k), h = VideoTrack.even(size.height * k)
            let c = config(w, h, several: false)
            c.ignoreShadowsSingleWindow = true
            jobs.append((filter, c, nil, CGRect(x: 0, y: 0, width: w, height: h)))
            size = CGSize(width: w, height: h)
        } else {
            let displays = content.displays.filter { wanted.isEmpty || wanted.contains($0.displayID) }
            guard let firstDisplay = displays.first else { throw Failure("noDisplay", "The display is gone") }
            let area = request.numbers("rect")   // points, from the top left of the display
            if source == "all" && displays.count > 1 {
                // the arrangement of the displays, in the resolution of the sharpest one
                let bounds = displays.reduce(displays[0].frame) { $0.union($1.frame) }
                let scale = displays.map { Screens.scale($0.displayID) }.max() ?? 1
                let k = scale * VideoTrack.fit(CGSize(width: bounds.width * scale, height: bounds.height * scale))
                size = CGSize(width: VideoTrack.even(bounds.width * k), height: VideoTrack.even(bounds.height * k))
                for display in displays {
                    let place = CGRect(x: ((display.frame.minX - bounds.minX) * k).rounded(), y: ((display.frame.minY - bounds.minY) * k).rounded(),
                                       width: CGFloat(VideoTrack.even(display.frame.width * k)), height: CGFloat(VideoTrack.even(display.frame.height * k)))
                    jobs.append((Screens.filter(display, in: content, hiding: pid), config(Int(place.width), Int(place.height), several: true), display, place))
                }
            } else {
                let scale = Screens.scale(firstDisplay.displayID)
                var points = CGRect(origin: .zero, size: firstDisplay.frame.size)
                if source == "area" && area.count == 4 { points = points.intersection(CGRect(x: area[0], y: area[1], width: area[2], height: area[3])) }
                guard points.width >= 8, points.height >= 8 else { throw Failure("noDisplay", "The area is outside the display") }
                let k = scale * VideoTrack.fit(CGSize(width: points.width * scale, height: points.height * scale))
                let w = VideoTrack.even(points.width * k), h = VideoTrack.even(points.height * k)
                let c = config(w, h, several: false)
                if source == "area" { c.sourceRect = points }
                size = CGSize(width: w, height: h)
                jobs.append((Screens.filter(firstDisplay, in: content, hiding: pid), c, firstDisplay, CGRect(origin: .zero, size: size)))
            }
        }

        let track = try VideoTrack(folder: folder, width: Int(size.width), height: Int(size.height), fps: fps, kbps: request.int("kbps", 20000),
                                   sources: jobs.map { PictureSource(place: $0.place) })
        video = track
        for job in jobs {
            let stream = SCStream(filter: job.filter, configuration: job.config, delegate: self)
            try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: track.queue)
            pictures.append((stream, job.display))
        }
        for picture in pictures { try waitForDone(15) { picture.stream.startCapture(completionHandler: $0) } }
        guard track.started.wait(timeout: .now() + 8) == .success else { throw Failure("noFrames", "macOS sent no picture") }
    }

    /// The Mac's sound is a stream of its own, so it is the same for a window, an area and "audio only".
    private func startSystemSound(_ content: SCShareableContent) throws {
        guard let display = content.displays.first(where: { $0.displayID == CGMainDisplayID() }) ?? content.displays.first else { throw Failure("noDisplay", "No display") }
        let c = SCStreamConfiguration()
        c.width = 2; c.height = 2
        c.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        c.capturesAudio = true
        c.sampleRate = 48000
        c.channelCount = 2
        c.excludesCurrentProcessAudio = true
        let stream = SCStream(filter: Screens.filter(display, in: content, hiding: pid), configuration: c, delegate: self)
        try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: soundQueue)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: soundQueue)   // ignored; without it macOS logs an error for every frame
        system = SoundTrack(kind: "sys", folder: folder)
        soundStream = stream
        soundDisplay = display
        do { try waitForDone(15) { stream.startCapture(completionHandler: $0) } } catch { system = nil; soundStream = nil; throw error }
    }

    private func startMicrophone(_ id: String) throws {
        guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized else { throw Failure("noMicPermission", "The microphone is off for Capture") }
        guard let device = (id.isEmpty ? nil : AVCaptureDevice(uniqueID: id)) ?? AVCaptureDevice.default(for: .audio) else { throw Failure("noMic", "No microphone found") }
        let session = AVCaptureSession()
        let input = try AVCaptureDeviceInput(device: device)
        let output = AVCaptureAudioDataOutput()
        var settings: [String: Any] = [AVFormatIDKey: kAudioFormatLinearPCM, AVLinearPCMBitDepthKey: 32, AVLinearPCMIsFloatKey: true,
                                       AVLinearPCMIsBigEndianKey: false, AVLinearPCMIsNonInterleaved: false]
        // an interface with many inputs: keep it stereo
        if let basic = CMAudioFormatDescriptionGetStreamBasicDescription(device.activeFormat.formatDescription), basic.pointee.mChannelsPerFrame > 2 {
            settings[AVNumberOfChannelsKey] = 2
        }
        output.audioSettings = settings
        guard session.canAddInput(input), session.canAddOutput(output) else { throw Failure("noMic", "The microphone can't be opened") }
        session.addInput(input)
        session.addOutput(output)
        output.setSampleBufferDelegate(self, queue: soundQueue)
        microphone = SoundTrack(kind: "mic", folder: folder)
        self.session = session
        session.startRunning()
        guard session.isRunning else { microphone = nil; self.session = nil; throw Failure("noMic", "The microphone did not start") }
    }

    /// Capture opened its first window after the recording started: look again, so that it stays out of the picture.
    func refresh() throws {
        let content = try Screens.content()
        for picture in pictures {
            guard let display = picture.display else { continue }
            let filter = Screens.filter(display, in: content, hiding: pid)
            try waitForDone(10) { picture.stream.updateContentFilter(filter, completionHandler: $0) }
        }
        if let stream = soundStream, let display = soundDisplay {
            let filter = Screens.filter(display, in: content, hiding: pid)
            try waitForDone(10) { stream.updateContentFilter(filter, completionHandler: $0) }
        }
    }

    // ---- samples

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard sample.isValid else { return }
        if type == .audio {
            if stream === soundStream { system?.append(sample, at: sample.presentationTimeStamp) }
            return
        }
        guard type == .screen, let index = pictures.firstIndex(where: { $0.stream === stream }),
              let info = (CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]])?.first,
              let raw = info[.status] as? Int, let status = SCFrameStatus(rawValue: raw), status == .complete || status == .started,
              let buffer = sample.imageBuffer else { return }
        video?.offer(buffer, at: sample.presentationTimeStamp, to: index)
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sample: CMSampleBuffer, from connection: AVCaptureConnection) {
        // the microphone runs on its own clock; the video on the Mac's
        var time = sample.presentationTimeStamp
        if let clock = session?.synchronizationClock { time = CMSyncConvertTime(time, from: clock, to: CMClockGetHostTimeClock()) }
        microphone?.append(sample, at: time)
    }

    /// "Stop sharing" in the menu bar, a display that was unplugged…: the app finishes the recording and keeps what there is.
    func stream(_ stream: SCStream, didStopWithError error: Error) {
        lock.lock(); let first = !ended; ended = true; lock.unlock()
        let f = Failure.from(error)
        Output.log("stream stopped: \(f.message)")
        if first { Output.send(["event": "stopped", "code": f.code, "message": f.message]) }
    }

    // ---- end

    private func close() {
        lock.lock(); ended = true; lock.unlock()
        for picture in pictures { try? waitForDone(5) { picture.stream.stopCapture(completionHandler: $0) } }
        if let stream = soundStream { try? waitForDone(5) { stream.stopCapture(completionHandler: $0) } }
        session?.stopRunning()
        soundQueue.sync {}
        if let awake = awake { ProcessInfo.processInfo.endActivity(awake) }
        awake = nil
    }

    func stop() throws -> [String: Any] {
        let end = Recording.now
        video?.stop(at: end)
        close()
        // the sound files first: they are complete then, even if finishing the video fails
        let tracks = [microphone, system].compactMap { $0 }
        let origin = video?.origin ?? tracks.compactMap { $0.first }.min()
        var result: [String: Any] = ["audio": Recording.summary(tracks, origin: origin)]
        if let video = video {
            result["duration"] = try video.finish(at: end)
            result["video"] = video.url.path
            result["width"] = video.width; result["height"] = video.height; result["fps"] = video.fps
        }
        return result
    }

    static func summary(_ tracks: [SoundTrack], origin: CMTime?) -> [[String: Any]] {
        tracks.compactMap { track in
            let seconds = track.finish()
            if let problem = track.problem { Output.log("\(track.kind): \(problem)") }
            guard seconds > 0, let first = track.first, let origin = origin else { return nil }
            return ["kind": track.kind, "file": track.url.path, "delay": (first - origin).seconds, "seconds": seconds]
        }
    }

    func cancel() {
        close()
        video?.cancel()
        _ = microphone?.finish(); _ = system?.finish()
    }
}

// MARK: - Test with generated pictures and sound

enum SelfTest {
    static func picture(_ width: Int, _ height: Int, _ step: Int, _ color: CGColor) -> CVPixelBuffer? {
        var made: CVPixelBuffer?
        let attributes = [kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any]()] as CFDictionary
        CVPixelBufferCreate(nil, width, height, kCVPixelFormatType_32BGRA, attributes, &made)
        guard let buffer = made else { return nil }
        CVPixelBufferLockBaseAddress(buffer, []); defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        let info = CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue
        guard let space = CGColorSpace(name: CGColorSpace.sRGB),
              let context = CGContext(data: CVPixelBufferGetBaseAddress(buffer), width: width, height: height, bitsPerComponent: 8,
                                      bytesPerRow: CVPixelBufferGetBytesPerRow(buffer), space: space, bitmapInfo: info) else { return nil }
        context.setFillColor(color)
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
        context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
        context.fill(CGRect(x: step * 8 % width, y: 0, width: 40, height: height))
        return buffer
    }

    /// Three seconds through the same writer a real recording uses: one source with 60 pictures/s, then two
    /// "displays" side by side. The sound starts half a second late and has a gap that must become silence.
    static func run(_ folder: String) throws {
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        let red = CGColor(red: 0.9, green: 0.2, blue: 0.25, alpha: 1), blue = CGColor(red: 0.2, green: 0.4, blue: 0.9, alpha: 1)
        for several in [false, true] {
            let sub = (folder as NSString).appendingPathComponent(several ? "two" : "one")
            try FileManager.default.createDirectory(atPath: sub, withIntermediateDirectories: true)
            let places = several ? [CGRect(x: 0, y: 0, width: 640, height: 480), CGRect(x: 640, y: 120, width: 320, height: 240)] : [CGRect(x: 0, y: 0, width: 640, height: 480)]
            let track = try VideoTrack(folder: sub, width: several ? 960 : 640, height: 480, fps: 60, kbps: 4000, sources: places.map { PictureSource(place: $0) })
            let sound = SoundTrack(kind: "sys", folder: sub)
            guard let format = AVAudioFormat(standardFormatWithSampleRate: 48000, channels: 2) else { throw Failure("failed", "No sound format") }
            let begin = CMClockGetTime(CMClockGetHostTimeClock())
            for step in 0..<180 {
                let time = begin + CMTime(value: CMTimeValue(step), timescale: 60)
                while CMClockGetTime(CMClockGetHostTimeClock()) < time { Thread.sleep(forTimeInterval: 0.002) }
                for (index, place) in places.enumerated() {
                    guard let buffer = picture(Int(place.width), Int(place.height), step, index == 0 ? red : blue) else { throw Failure("failed", "No picture buffer") }
                    track.queue.sync { track.offer(buffer, at: time, to: index) }
                }
                if step >= 30 && !(80..<120).contains(step), let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 800), let data = pcm.floatChannelData {
                    pcm.frameLength = 800
                    for i in 0..<800 {
                        let phase: Double = Double(step * 800 + i) * 2.0 * Double.pi * 440.0 / 48000.0
                        let value = Float(sin(phase) * 0.4)
                        data[0][i] = value; data[1][i] = value
                    }
                    sound.append(pcm, at: time)
                }
            }
            let end = CMClockGetTime(CMClockGetHostTimeClock())
            let duration = try track.finish(at: end)
            Output.send(["test": several ? "two" : "one", "video": track.url.path, "duration": duration, "width": track.width, "height": track.height,
                         "audio": Recording.summary([sound], origin: track.origin)])
        }
    }
}

// MARK: - Commands

final class Commands: @unchecked Sendable {
    private let queue = DispatchQueue(label: "capture.commands")
    private var recording: Recording?

    func handle(_ request: Request) {
        queue.async { [self] in
            var answer: [String: Any]
            do {
                answer = try run(request)
                answer["ok"] = true
            } catch {
                let f = Failure.from(error)
                answer = ["ok": false, "code": f.code, "message": f.message]
            }
            answer["id"] = request.int("id")
            Output.send(answer)
        }
    }

    private func run(_ r: Request) throws -> [String: Any] {
        switch r.text("cmd") {
        case "hello": return ["version": 1]
        case "permissions": return Permissions.state()
        case "askScreen": return ["screen": CGRequestScreenCaptureAccess()]
        case "askMic": Permissions.askMicrophone(); return Permissions.state()
        case "windows": return ["windows": try Screens.windows(hiding: r.int("pid"))]
        case "mics": return ["mics": Screens.microphones()]
        case "shot": return ["images": try Shot.take(into: r.text("dir"), cursor: r.bool("cursor"), hiding: r.int("pid"))]
        case "start":
            guard recording == nil else { throw Failure("busy", "Already recording") }
            let fresh = Recording(folder: r.text("dir"), pid: r.int("pid"))
            do {
                let answer = try fresh.start(r)
                recording = fresh
                return answer
            } catch { fresh.cancel(); throw error }
        case "refresh": try recording?.refresh(); return [:]
        case "stop":
            guard let current = recording else { throw Failure("notRecording", "Nothing is being recorded") }
            recording = nil
            return try current.stop()
        case "cancel":
            recording?.cancel(); recording = nil
            return [:]
        default: throw Failure("unknown", "Unknown command")
        }
    }

    /// The app is gone: end quietly.
    func quit() { queue.sync { recording?.cancel(); recording = nil } }
}

@main
enum CaptureHelper {
    static func main() {
        signal(SIGPIPE, SIG_IGN)
        let arguments = CommandLine.arguments
        if arguments.count == 3 && arguments[1] == "--selftest" {
            do { try SelfTest.run(arguments[2]); exit(0) } catch {
                Output.log("selftest: \(Failure.from(error).message)")
                exit(1)
            }
        }
        // the window server connection these frameworks expect; never shows anything
        let app = NSApplication.shared
        app.setActivationPolicy(.prohibited)
        let commands = Commands()
        Thread.detachNewThread {
            while let line = readLine(strippingNewline: true) {
                guard let object = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any] else { continue }
                commands.handle(Request(raw: object))
            }
            commands.quit()
            exit(0)
        }
        app.run()
    }
}
