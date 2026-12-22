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
import VideoToolbox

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

/// One captured display, area or window and where its picture goes in the video. New pictures come in on their own queue and only
/// wait here, so slow painting or encoding never holds up the stream that delivers them.
final class PictureSource: @unchecked Sendable {
    struct Picture { let buffer: CVPixelBuffer; let time: CMTime; let number: Int }

    let place: CGRect            // pixels, origin at the top left
    private let lock = NSLock()
    private var waiting: [Picture] = []   // oldest first; the first one may be on show already
    private var lastShown = -1
    private var offered = 0, shown = 0, pushedOut = 0, passedOver = 0
    private var firstTime: CMTime?, lastTime: CMTime?

    init(place: CGRect) { self.place = place }

    /// The stream has 8 buffers in all, some of them are in the encoder: never keep more than 4.
    func offer(_ buffer: CVPixelBuffer, at time: CMTime) {
        lock.lock(); defer { lock.unlock() }
        waiting.append(Picture(buffer: buffer, time: time, number: offered))
        offered += 1
        if firstTime == nil { firstTime = time }
        lastTime = time
        if waiting.count > 4 {
            if waiting.removeFirst().number > lastShown { pushedOut += 1 }
        }
    }

    var newest: CMTime? { lock.lock(); defer { lock.unlock() }; return waiting.last?.time }

    /// The picture that was on the screen at `time`.
    func show(at time: CMTime) -> Picture? {
        lock.lock(); defer { lock.unlock() }
        while waiting.count > 1 && waiting[1].time <= time {
            if waiting.removeFirst().number > lastShown { passedOver += 1 }
        }
        guard let picture = waiting.first else { return nil }
        if picture.number > lastShown { shown += 1; lastShown = picture.number }
        return picture
    }

    func clear() { lock.lock(); waiting.removeAll(); lock.unlock() }

    /// offered = shown + pushedOut (the writer was late) + passedOver (more pictures than places in the video) + left (after the end)
    var report: [String: Any] {
        lock.lock(); defer { lock.unlock() }
        return ["offered": offered, "shown": shown, "pushedOut": pushedOut, "passedOver": passedOver, "left": offered - shown - pushedOut - passedOver,
                "firstTime": firstTime?.seconds ?? 0, "lastTime": lastTime?.seconds ?? 0]
    }
}

/// Decides which places ("slots") of the constant frame rate are written. A Mac that keeps up gets every one. One that doesn't gets
/// every 2nd, 3rd… place for a while: fewer pictures, evenly spread and each at its right time, instead of old ones that pile up.
struct Pacer {
    let fps: Int64
    private(set) var next: Int64 = 0
    private(set) var step: Int64 = 1
    private var trouble = Int64.min / 2      // when it was late for the last time
    private var calmFrom: Int64 = 0          // from then on it may try more pictures again
    private var patience: Double = 2         // seconds

    init(fps: Int) { self.fps = Int64(fps) }

    /// `due`: the newest slot whose time has come. Nil: nothing to write yet.
    mutating func take(due: Int64) -> Int64? {
        guard due >= next else { return nil }
        if due - next > 2 {
            // once can be a hiccup; twice within a second means that it can't keep up
            if due - trouble < fps {
                step = min(step + 1, max(1, fps / 5))
                if due - calmFrom < fps { patience = min(patience * 2, 30) }
            }
            trouble = due
            calmFrom = due + Int64(patience * Double(fps))
            next = due
        } else if step > 1 && due >= calmFrom {
            step -= 1
            calmFrom = due + Int64(patience * Double(fps))
        }
        let slot = next
        next = slot + step
        return slot
    }
}

/// Writes H.264 with a constant frame rate: screens only send a picture when something changes, so the last one is repeated.
/// Three queues: `inbox` takes the pictures, `queue` chooses, paints and hands them to the encoder, `fileQueue` writes the result.
final class VideoTrack: @unchecked Sendable {
    let url: URL
    let width: Int, height: Int, fps: Int
    let inbox = DispatchQueue(label: "capture.pictures", qos: .userInteractive)
    let started = DispatchSemaphore(value: 0)
    let sources: [PictureSource]
    private(set) var origin: CMTime?

    private let queue = DispatchQueue(label: "capture.video", qos: .userInteractive)
    private let fileQueue = DispatchQueue(label: "capture.file", qos: .userInitiated)
    private let writer: AVAssetWriter
    private let input: AVAssetWriterInput
    private let encoder: VTCompressionSession
    private let painter: CIContext?
    private var pool: CVPixelBufferPool?
    private var began = false                 // inbox
    // queue
    private var timer: DispatchSourceTimer?
    private var pacer: Pacer
    private var end: CMTime?
    private var reported = false, saidSlow = false
    private var painted: (numbers: [Int], buffer: CVPixelBuffer)?
    private var lastNumbers: [Int] = []
    private var lastSlot: Int64 = -1, longestGap: Int64 = 0
    private var repeated = 0, paints = 0
    private var paintTime = 0.0, worstPaint = 0.0, lastTick = 0.0, longestStall = 0.0, lastRoom = 0.0
    private var windowStart: Int64 = 0, windowWritten: Int64 = 0
    // gate
    private let gate = NSLock()
    private var inEncoder = 0, handed = 0, written = 0, encoderDropped = 0
    private var encodeTime = 0.0, worstEncode = 0.0
    private var problem: String?

    private static var clock: Double { Double(DispatchTime.now().uptimeNanoseconds) / 1_000_000_000 }

    /// The H.264 encoders in Macs stop at 4096 × 2304 pixels; larger pictures are scaled down evenly.
    static func fit(_ size: CGSize) -> CGFloat {
        guard size.width > 0, size.height > 0 else { return 1 }
        return min(1, 4096 / max(size.width, size.height), (4096 * 2304 / (size.width * size.height)).squareRoot())
    }

    static func even(_ value: CGFloat) -> Int { max(2, Int(value.rounded()) / 2 * 2) }

    init(folder: String, width: Int, height: Int, fps: Int, kbps: Int, sources: [PictureSource]) throws {
        url = URL(fileURLWithPath: folder).appendingPathComponent("video.mov")
        self.width = width; self.height = height; self.fps = fps; self.sources = sources
        pacer = Pacer(fps: fps)

        // Apple's encoder directly instead of through AVAssetWriter: only so it tells how long a picture takes and how many are waiting
        var made: VTCompressionSession?
        let wish = [kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder as String: true] as CFDictionary
        let status = VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height), codecType: kCMVideoCodecType_H264, encoderSpecification: wish,
                                                imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &made)
        guard status == noErr, let session = made else { throw Failure("encoder", "The video encoder refused \(width)×\(height) (\(status))") }
        encoder = session
        let settings: [(CFString, CFTypeRef)] = [
            (kVTCompressionPropertyKey_RealTime, NSNumber(value: true)),
            (kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_High_AutoLevel),
            (kVTCompressionPropertyKey_AllowFrameReordering, NSNumber(value: false)),
            (kVTCompressionPropertyKey_AverageBitRate, NSNumber(value: max(500, kbps) * 1000)),
            (kVTCompressionPropertyKey_ExpectedFrameRate, NSNumber(value: fps)),
            // a key frame every second: fast cutting starts there
            (kVTCompressionPropertyKey_MaxKeyFrameInterval, NSNumber(value: fps)),
            (kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, NSNumber(value: 1)),
            (kVTCompressionPropertyKey_ColorPrimaries, kCVImageBufferColorPrimaries_ITU_R_709_2),
            (kVTCompressionPropertyKey_TransferFunction, kCVImageBufferTransferFunction_ITU_R_709_2),
            (kVTCompressionPropertyKey_YCbCrMatrix, kCVImageBufferYCbCrMatrix_ITU_R_709_2),
        ]
        for (key, value) in settings {
            let answer = VTSessionSetProperty(session, key: key, value: value)
            if answer != noErr { Output.log("encoder: \(key) not taken (\(answer))") }
        }
        VTCompressionSessionPrepareToEncodeFrames(session)

        writer = try AVAssetWriter(outputURL: url, fileType: .mov)
        input = AVAssetWriterInput(mediaType: .video, outputSettings: nil)   // compressed already
        input.expectsMediaDataInRealTime = true
        // several displays are painted into one picture; a single source goes to the encoder untouched
        painter = sources.count > 1 ? CIContext() : nil
        if sources.count > 1 {
            let attributes: [String: Any] = [
                kCVPixelBufferPixelFormatTypeKey as String: Int(kCVPixelFormatType_32BGRA),
                kCVPixelBufferWidthKey as String: width, kCVPixelBufferHeightKey as String: height,
                kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any](),
            ]
            CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool)
        }
        guard writer.canAdd(input) else { throw Failure("encoder", "The video file can't be written") }
        writer.add(input)
        writer.movieFragmentInterval = CMTime(value: 10, timescale: 1)   // after a crash all but the last seconds are still there
        guard writer.startWriting() else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video file can't be written") }
        writer.startSession(atSourceTime: .zero)
    }

    deinit { VTCompressionSessionInvalidate(encoder) }

    /// A new picture of one source (on `inbox`). Never waits.
    func offer(_ buffer: CVPixelBuffer, at time: CMTime, to index: Int) {
        sources[index].offer(buffer, at: time)
        guard !began else { return }
        let times = sources.map { $0.newest }
        guard times.allSatisfy({ $0 != nil }), let first = times.compactMap({ $0 }).max() else { return }
        began = true
        queue.async { [self] in
            origin = first
            lastTick = VideoTrack.clock; lastRoom = lastTick
            let ticker = DispatchSource.makeTimerSource(flags: .strict, queue: queue)
            ticker.schedule(deadline: .now(), repeating: 1 / Double(fps), leeway: .milliseconds(1))
            ticker.setEventHandler { [weak self] in self?.tick() }
            ticker.resume()
            timer = ticker
            started.signal()
        }
    }

    private func slotTime(_ slot: Int64) -> CMTime { CMTime(value: slot, timescale: CMTimeScale(fps)) }

    /// The newest slot at this moment of the clock.
    private func newestSlot(at time: CMTime) -> Int64 {
        guard let origin = origin else { return -1 }
        return Int64(((time - origin).seconds * Double(fps) + 0.001).rounded(.down))
    }

    private func tick() {
        let now = VideoTrack.clock
        longestStall = max(longestStall, now - lastTick)
        // a little behind the clock, so that every picture that belongs to a slot has arrived
        let behind = CMTime(seconds: max(0.02, 2 / Double(fps)), preferredTimescale: 1000)
        fill { CMClockGetTime(CMClockGetHostTimeClock()) - behind }
        lastTick = VideoTrack.clock
        if hasRoom { lastRoom = lastTick } else if lastTick - lastRoom > 5 {
            gate.lock(); if problem == nil { problem = "The video encoder does not answer" }; gate.unlock()
        }
        watch()
    }

    /// Writes the slots that are due, as long as the encoder has room. The clock is read again for each one, because painting takes time.
    private func fill(_ clock: () -> CMTime) {
        gate.lock(); let trouble = problem; gate.unlock()
        if trouble != nil || writer.status == .failed {   // a full disk…: say so at once, the app then saves what there is
            if !reported {
                reported = true
                Output.send(["event": "stopped", "code": "encoder", "message": trouble ?? writer.error?.localizedDescription ?? "The video encoder stopped"])
            }
            return
        }
        while hasRoom {
            var limit = clock()
            if let end = end, limit > end { limit = end }
            guard let slot = pacer.take(due: newestSlot(at: limit)) else { return }
            write(slot)
        }
    }

    private var hasRoom: Bool { gate.lock(); defer { gate.unlock() }; return inEncoder < (fps > 60 ? 4 : 3) }

    private func write(_ slot: Int64) {
        guard let origin = origin else { return }
        let time = origin + slotTime(slot) + CMTime(value: 1, timescale: CMTimeScale(fps * 2))
        let pictures = sources.compactMap { $0.show(at: time) }
        guard pictures.count == sources.count else { return }
        let numbers = pictures.map { $0.number }
        guard let buffer = painter == nil ? pictures[0].buffer : paint(pictures, numbers) else { return }
        if numbers == lastNumbers { repeated += 1 }
        lastNumbers = numbers
        if lastSlot >= 0 { longestGap = max(longestGap, slot - lastSlot) }
        lastSlot = slot
        windowWritten += 1

        gate.lock(); inEncoder += 1; handed += 1; gate.unlock()
        let begin = VideoTrack.clock
        let status = VTCompressionSessionEncodeFrame(encoder, imageBuffer: buffer, presentationTimeStamp: slotTime(slot), duration: .invalid, frameProperties: nil, infoFlagsOut: nil) { [self] status, flags, sample in
            let took = VideoTrack.clock - begin
            fileQueue.async { [self] in store(status, flags, sample, took) }
        }
        if status != noErr { fileQueue.async { [self] in store(status, [], nil, 0) } }
    }

    /// On `fileQueue`, in the order of the pictures.
    private func store(_ status: OSStatus, _ flags: VTEncodeInfoFlags, _ sample: CMSampleBuffer?, _ took: Double) {
        var failure: String?
        var stored = false
        if status != noErr { failure = "The video encoder stopped (\(status))" }
        else if let sample = sample, !flags.contains(.frameDropped) {
            // leaving out a compressed picture would damage those after it: wait, the pacer slows down meanwhile
            for _ in 0..<2000 where !input.isReadyForMoreMediaData && writer.status == .writing { Thread.sleep(forTimeInterval: 0.001) }
            if input.isReadyForMoreMediaData && writer.status == .writing { stored = input.append(sample) }
            if !stored { failure = writer.error?.localizedDescription ?? "The video file can't be written" }
        }
        gate.lock(); defer { gate.unlock() }
        inEncoder -= 1
        encodeTime += took; worstEncode = max(worstEncode, took)
        if stored { written += 1 } else if failure == nil { encoderDropped += 1 }
        if problem == nil { problem = failure }
    }

    /// Several displays in one picture. Unchanged ones are not painted again.
    private func paint(_ pictures: [PictureSource.Picture], _ numbers: [Int]) -> CVPixelBuffer? {
        if let painted = painted, painted.numbers == numbers { return painted.buffer }
        guard let pool = pool, let painter = painter, let space = CGColorSpace(name: CGColorSpace.sRGB) else { return nil }
        let begin = VideoTrack.clock
        var made: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &made)
        guard let output = made else { return nil }
        let full = CGRect(x: 0, y: 0, width: width, height: height)
        var picture = CIImage(color: .black).cropped(to: full)
        for (source, content) in zip(sources, pictures) {
            let image = CIImage(cvPixelBuffer: content.buffer)
            // Core Image counts from the bottom left
            let move = CGAffineTransform(translationX: source.place.minX, y: CGFloat(height) - source.place.maxY)
            picture = image.transformed(by: move).composited(over: picture)
        }
        painter.render(picture, to: output, bounds: full, colorSpace: space)
        painted = (numbers, output)
        let took = VideoTrack.clock - begin
        paints += 1; paintTime += took; worstPaint = max(worstPaint, took)
        return output
    }

    /// Tells the app (once) when this Mac writes clearly fewer pictures than asked for.
    private func watch() {
        let slots = pacer.next - windowStart
        guard slots >= Int64(fps) * 2 else { return }
        if !saidSlow && Double(windowWritten) < Double(slots) * 0.85 {
            saidSlow = true
            Output.send(["event": "slow", "fps": Int((Double(windowWritten) / Double(slots) * Double(fps)).rounded()), "wanted": fps])
        }
        windowStart = pacer.next; windowWritten = 0
    }

    /// The user pressed stop: nothing later than this belongs to the recording, although closing the streams takes a moment.
    func stop(at time: CMTime) { queue.sync { end = time } }

    /// Writes everything up to `end` and closes the file. Returns the length in seconds.
    func finish(at end: CMTime) throws -> Double {
        let slots: Int64 = try queue.sync { () throws -> Int64 in
            timer?.cancel(); timer = nil
            self.end = end
            guard origin != nil else { throw Failure("noFrames", "macOS sent no picture") }
            let last = max(0, newestSlot(at: end))
            for _ in 0..<1000 {   // up to 2 s for a busy encoder
                fill { end }
                if pacer.next >= last && hasRoom { break }
                Thread.sleep(forTimeInterval: 0.002)
            }
            if lastSlot < last { write(last) }   // always there: it ends the video
            sources.forEach { $0.clear() }
            painted = nil
            return last + 1
        }
        VTCompressionSessionCompleteFrames(encoder, untilPresentationTimeStamp: .invalid)
        fileQueue.sync {}
        gate.lock(); let trouble = problem; gate.unlock()
        if let trouble = trouble { throw Failure("encoder", trouble) }
        guard writer.status == .writing else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video file can't be written") }
        input.markAsFinished()
        writer.endSession(atSourceTime: slotTime(slots))   // the last picture stays until then
        let done = DispatchSemaphore(value: 0)
        writer.finishWriting { done.signal() }
        guard done.wait(timeout: .now() + 30) == .success, writer.status == .completed else {
            throw Failure("encoder", writer.error?.localizedDescription ?? "The video file could not be finished")
        }
        return Double(slots) / Double(fps)
    }

    func cancel() {
        queue.sync { timer?.cancel(); timer = nil }
        VTCompressionSessionCompleteFrames(encoder, untilPresentationTimeStamp: .invalid)
        fileQueue.sync {}
        if writer.status == .writing { writer.cancelWriting() }
    }

    /// What happened to the pictures, for the log, the tests and the note to the user. Times in milliseconds, clock times in seconds.
    func report(slots: Int64) -> [String: Any] {
        var id: CFString?, hardware: CFBoolean?
        _ = withUnsafeMutablePointer(to: &id) { VTSessionCopyProperty(encoder, key: kVTCompressionPropertyKey_EncoderID, allocator: nil, valueOut: $0) }
        _ = withUnsafeMutablePointer(to: &hardware) { VTSessionCopyProperty(encoder, key: kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, allocator: nil, valueOut: $0) }
        func ms(_ seconds: Double) -> Double { (seconds * 10000).rounded() / 10 }
        return queue.sync { () -> [String: Any] in
            gate.lock(); defer { gate.unlock() }
            return ["encoder": (id as String?) ?? "?", "hardware": hardware.map { CFBooleanGetValue($0) } ?? false,
                    "encodeMs": ms(encodeTime / Double(max(1, handed))), "encodeMsWorst": ms(worstEncode),
                    "paints": paints, "paintMs": ms(paintTime / Double(max(1, paints))), "paintMsWorst": ms(worstPaint), "stallMs": ms(longestStall),
                    "sources": sources.map { $0.report }, "origin": origin?.seconds ?? 0,
                    "slots": slots, "written": written, "repeated": repeated, "skipped": slots - Int64(written), "encoderDropped": encoderDropped, "longestGap": longestGap]
        }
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
            try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: track.inbox)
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
            let duration = try video.finish(at: end)
            let report = video.report(slots: Int64((duration * Double(video.fps)).rounded()))
            result["duration"] = duration
            result["report"] = report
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

    /// Like a real screen: every picture shows where the white bar is at that very moment and carries the time it was made, however late
    /// this program gets to run. `rate` new pictures a second for `seconds`; the sound comes from a thread of its own.
    static func record(_ name: String, into folder: String, places: [CGRect], fps: Int, rate: Int, seconds: Double) throws -> [String: Any] {
        let sub = (folder as NSString).appendingPathComponent(name)
        try? FileManager.default.removeItem(atPath: sub)
        try FileManager.default.createDirectory(atPath: sub, withIntermediateDirectories: true)
        let colors = [CGColor(red: 0.9, green: 0.2, blue: 0.25, alpha: 1), CGColor(red: 0.2, green: 0.4, blue: 0.9, alpha: 1)]
        // drawn beforehand, so that the test itself costs nothing while it runs; the bar is back at the left after `round` pictures
        let round = Int(places[0].width) / 8
        var drawn: [[CVPixelBuffer]] = []
        for (index, place) in places.enumerated() {
            var row: [CVPixelBuffer] = []
            for step in 0..<round {
                guard let buffer = picture(Int(place.width), Int(place.height), step, colors[index]) else { throw Failure("failed", "No picture buffer") }
                row.append(buffer)
            }
            drawn.append(row)
        }
        let pictures = drawn
        let size = places.reduce(CGRect.zero) { $0.union($1) }
        let track = try VideoTrack(folder: sub, width: Int(size.width), height: Int(size.height), fps: fps, kbps: 4000, sources: places.map { PictureSource(place: $0) })
        let sound = SoundTrack(kind: "sys", folder: sub)
        let clock: () -> CMTime = { CMClockGetTime(CMClockGetHostTimeClock()) }
        let begin = clock()

        // a tone from 0.5 s on, silent between 1.3 and 2 s: the missing part must become silence of the right length
        let soundDone = DispatchSemaphore(value: 0)
        Thread.detachNewThread {
            defer { soundDone.signal() }
            guard let format = AVAudioFormat(standardFormatWithSampleRate: 48000, channels: 2) else { return }
            for part in 50..<Int(seconds * 100) where !(130..<200).contains(part) {
                let time = begin + CMTime(value: CMTimeValue(part), timescale: 100)
                while clock() < time { Thread.sleep(forTimeInterval: 0.002) }
                guard let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 480), let data = pcm.floatChannelData else { return }
                pcm.frameLength = 480
                for i in 0..<480 {
                    let phase: Double = Double(part * 480 + i) * 2.0 * Double.pi * 440.0 / 48000.0
                    let value = Float(sin(phase) * 0.4)
                    data[0][i] = value; data[1][i] = value
                }
                sound.append(pcm, at: time)
            }
        }

        var last = -1, late = 0.0, before = 0.0
        while true {
            let now = clock(), elapsed = (now - begin).seconds
            if elapsed >= seconds { break }
            let step = Int(elapsed * Double(rate))
            if step != last {
                late = max(late, elapsed - before); before = elapsed; last = step
                track.inbox.async { for index in places.indices { track.offer(pictures[index][step % round], at: now, to: index) } }
            }
            Thread.sleep(forTimeInterval: 0.001)
        }
        let end = clock()
        track.stop(at: end)
        soundDone.wait()
        track.inbox.sync {}
        let duration = try track.finish(at: end)
        var result = track.report(slots: Int64((duration * Double(fps)).rounded()))
        result["test"] = name; result["fps"] = fps; result["rate"] = rate; result["round"] = round; result["width"] = track.width; result["height"] = track.height
        result["duration"] = duration
        result["begin"] = begin.seconds; result["wall"] = (end - (track.origin ?? begin)).seconds   // how long it really took
        result["feedGapMs"] = (late * 1000).rounded()
        result["audio"] = Recording.summary([sound], origin: track.origin)
        Output.send(result)
        return result
    }

    static func run(_ folder: String) throws {
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        // two recordings at full load: a slow Mac may leave out pictures here, but must do it evenly, keep the time and say so
        var all = [try record("one", into: folder, places: [CGRect(x: 0, y: 0, width: 640, height: 480)], fps: 60, rate: 60, seconds: 3)]
        all.append(try record("two", into: folder, places: [CGRect(x: 0, y: 0, width: 640, height: 480), CGRect(x: 640, y: 120, width: 320, height: 240)], fps: 60, rate: 60, seconds: 3))
        // and one that this Mac can carry with room to spare, going by what a picture just cost: nothing at all may get lost.
        // A virtual Mac sometimes stands still for a moment, so it gets three tries; every one is in the report
        let cost = (all[0]["encodeMs"] as? Double ?? 0)
        let fps = [60, 30, 20].first { cost * 3 < 1000 / Double($0) } ?? 15
        for _ in 0..<3 {
            let easy = try record("easy", into: folder, places: [CGRect(x: 0, y: 0, width: 320, height: 480)], fps: fps, rate: fps, seconds: 3)
            all.append(easy)
            let source = (easy["sources"] as? [[String: Any]])?.first ?? [:]
            if (easy["skipped"] as? Int64 ?? 1) == 0 && (source["pushedOut"] as? Int ?? 1) + (source["passedOver"] as? Int ?? 1) == 0 { break }
        }
        let file = URL(fileURLWithPath: folder).appendingPathComponent("report.json")
        try JSONSerialization.data(withJSONObject: all, options: [.prettyPrinted, .sortedKeys]).write(to: file)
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
