// capture-helper: the recording engine of Capture for Mac (ScreenCaptureKit + AVFoundation).
//
// The C# app starts this program once and talks to it over stdin/stdout, one JSON object per line. See PROTOCOL.md next to
// this file. It is a separate program so that a problem in a recording can't take the app down, and because these frameworks
// are far simpler to use from Swift than from C#. macOS counts it as part of Capture.app, so the permissions are the app's.
//
// Build (package.sh and the GitHub Mac job do this):
//   swiftc -O -swift-version 5 -parse-as-library -target arm64-apple-macos14.0 CaptureHelper.swift -o capture-helper
// Tests without any permission (generated pictures and sound only):  capture-helper --selftest <folder>   and   --encoders <folder>

import AppKit
import AVFoundation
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

    /// `due`: the newest slot whose time has come. `fullness`: how much of the room for waiting pictures is used (0…1). Nil: nothing to do yet.
    mutating func take(due: Int64, fullness: Double) -> Int64? {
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
        } else if step > 1 && due >= calmFrom && fullness < 0.25 {
            step -= 1
            calmFrom = due + Int64(patience * Double(fps))
        }
        // more than half full: thin out early and evenly, so that it never overflows and the end of the recording needn't wait long
        let least = min(1 + Int64(max(0, fullness - 0.5) * 8), max(1, fps / 5))
        if step < least { step = least; calmFrom = due + Int64(patience * Double(fps)) }
        let slot = next
        next = slot + step
        return slot
    }
}

/// Pixel buffers. The whole video path works in 420v (8 bit, video range, one plane of brightness and one of colour at half size): that is
/// what the encoders take, so nothing is converted, and it is less than half the memory of BGRA to copy.
enum Pixels {
    static let format = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange

    /// Says which colours the numbers stand for (BT.709); AVAssetWriter writes it into the file. ScreenCaptureKit says the same about its
    /// pictures, this makes sure of it. Without it players have to guess.
    static func mark(_ buffer: CVPixelBuffer) {
        CVBufferSetAttachment(buffer, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(buffer, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(buffer, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2, .shouldPropagate)
    }

    static func pool(_ width: Int, _ height: Int, _ format: OSType) -> CVPixelBufferPool? {
        var made: CVPixelBufferPool?
        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: Int(format),
            kCVPixelBufferWidthKey as String: width, kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any](),
        ]
        CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &made)
        return made
    }

    static func new(_ pool: CVPixelBufferPool) -> CVPixelBuffer? {
        var made: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &made)
        return made
    }

    /// The same picture in memory of our own (same size and format).
    static func copy(_ source: CVPixelBuffer, _ pool: CVPixelBufferPool) -> CVPixelBuffer? {
        guard let target = new(pool) else { return nil }
        CVPixelBufferLockBaseAddress(source, .readOnly); defer { CVPixelBufferUnlockBaseAddress(source, .readOnly) }
        CVPixelBufferLockBaseAddress(target, []); defer { CVPixelBufferUnlockBaseAddress(target, []) }
        func rows(_ from: UnsafeMutableRawPointer?, _ fromRow: Int, _ to: UnsafeMutableRawPointer?, _ toRow: Int, _ height: Int) {
            guard let from = from, let to = to else { return }
            if fromRow == toRow { memcpy(to, from, height * toRow); return }
            for y in 0..<height { memcpy(to + y * toRow, from + y * fromRow, min(fromRow, toRow)) }
        }
        let planes = CVPixelBufferGetPlaneCount(source)
        if planes == 0 {
            rows(CVPixelBufferGetBaseAddress(source), CVPixelBufferGetBytesPerRow(source), CVPixelBufferGetBaseAddress(target), CVPixelBufferGetBytesPerRow(target), CVPixelBufferGetHeight(source))
        }
        for plane in 0..<planes {
            rows(CVPixelBufferGetBaseAddressOfPlane(source, plane), CVPixelBufferGetBytesPerRowOfPlane(source, plane),
                 CVPixelBufferGetBaseAddressOfPlane(target, plane), CVPixelBufferGetBytesPerRowOfPlane(target, plane), CVPixelBufferGetHeightOfPlane(source, plane))
        }
        CVBufferPropagateAttachments(source, target)
        return target
    }

    /// Puts a picture into a larger one, both in 420v; x and y are even, in pixels from the top left.
    static func place(_ source: CVPixelBuffer, into target: CVPixelBuffer, x: Int, y: Int) {
        CVPixelBufferLockBaseAddress(source, .readOnly); defer { CVPixelBufferUnlockBaseAddress(source, .readOnly) }
        CVPixelBufferLockBaseAddress(target, []); defer { CVPixelBufferUnlockBaseAddress(target, []) }
        guard CVPixelBufferGetPlaneCount(source) == 2, CVPixelBufferGetPlaneCount(target) == 2, x >= 0, y >= 0 else { return }
        let width = min(CVPixelBufferGetWidth(source), CVPixelBufferGetWidth(target) - x), height = min(CVPixelBufferGetHeight(source), CVPixelBufferGetHeight(target) - y)
        guard width > 0, height > 0 else { return }
        for plane in 0..<2 {
            guard let from = CVPixelBufferGetBaseAddressOfPlane(source, plane), let to = CVPixelBufferGetBaseAddressOfPlane(target, plane) else { return }
            let fromRow = CVPixelBufferGetBytesPerRowOfPlane(source, plane), toRow = CVPixelBufferGetBytesPerRowOfPlane(target, plane)
            // the colour plane has half the lines, and one pair of bytes for two pixels: a line is as long as one of the other plane
            let top = plane == 0 ? y : y / 2, lines = plane == 0 ? height : height / 2
            for line in 0..<lines { memcpy(to + (top + line) * toRow + x, from + line * fromRow, width) }
        }
    }

    /// One colour everywhere; without numbers: black.
    static func fill(_ target: CVPixelBuffer, _ luma: UInt8 = 16, _ cb: UInt8 = 128, _ cr: UInt8 = 128, from left: Int = 0, to right: Int = .max) {
        CVPixelBufferLockBaseAddress(target, []); defer { CVPixelBufferUnlockBaseAddress(target, []) }
        guard CVPixelBufferGetPlaneCount(target) == 2, let bright = CVPixelBufferGetBaseAddressOfPlane(target, 0), let colour = CVPixelBufferGetBaseAddressOfPlane(target, 1) else { return }
        let width = min(CVPixelBufferGetWidth(target), right) - left, height = CVPixelBufferGetHeight(target)
        guard width > 0 else { return }
        let brightRow = CVPixelBufferGetBytesPerRowOfPlane(target, 0), colourRow = CVPixelBufferGetBytesPerRowOfPlane(target, 1)
        for line in 0..<height { memset(bright + line * brightRow + left, Int32(luma), width) }
        for line in 0..<height / 2 {
            let row = (colour + line * colourRow + left).assumingMemoryBound(to: UInt8.self)
            if cb == cr { memset(row, Int32(cb), width); continue }
            for pair in 0..<width / 2 { row[pair * 2] = cb; row[pair * 2 + 1] = cr }
        }
    }
}

/// Which H.264 encoder this Mac has for a size.
enum EncoderInfo {
    static func ask(_ width: Int, _ height: Int) -> (id: String, hardware: Bool) {
        var made: VTCompressionSession?
        let wish = [kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder as String: true] as CFDictionary
        VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height), codecType: kCMVideoCodecType_H264, encoderSpecification: wish,
                                   imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &made)
        guard let session = made else { return ("none", false) }
        defer { VTCompressionSessionInvalidate(session) }
        var id: CFString?, hardware: CFBoolean?
        _ = withUnsafeMutablePointer(to: &id) { VTSessionCopyProperty(session, key: kVTCompressionPropertyKey_EncoderID, allocator: nil, valueOut: $0) }
        _ = withUnsafeMutablePointer(to: &hardware) { VTSessionCopyProperty(session, key: kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, allocator: nil, valueOut: $0) }
        return ((id as String?) ?? "?", hardware.map { CFBooleanGetValue($0) } ?? false)
    }
}

/// Writes H.264 with a constant frame rate: screens only send a picture when something changes, so the last one is repeated.
/// `inbox` takes the pictures and never waits; `queue` chooses, paints and writes.
///
/// AVAssetWriter drives the encoder. Encoders may hold back pictures before they give out the first one (Apple's software encoder does,
/// without a limit): AVAssetWriter knows how many it needs and says through isReadyForMoreMediaData when it has enough. A limit of our own
/// on pictures in the encoder once starved it: it waited for more, and nothing came out until the end.
///
/// Pictures are chosen at their time and wait in `jobs` until the encoder takes them. A software encoder can stand still for seconds, most
/// of all at the start; without the queue those pictures, the beginning of the recording, would be lost.
final class VideoTrack: @unchecked Sendable {
    let url: URL
    let width: Int, height: Int, fps: Int
    let inbox = DispatchQueue(label: "capture.pictures", qos: .userInteractive)
    let started = DispatchSemaphore(value: 0)
    let sources: [PictureSource]
    private(set) var origin: CMTime?

    private let queue = DispatchQueue(label: "capture.video", qos: .userInteractive)
    private let writer: AVAssetWriter
    private let input: AVAssetWriterInput
    private let adaptor: AVAssetWriterInputPixelBufferAdaptor
    private let encoder: (id: String, hardware: Bool)
    private let covered: Bool                 // the displays leave no black part
    private var pool: CVPixelBufferPool?
    private var began = false                 // inbox
    // queue
    private var timer: DispatchSourceTimer?
    private var pacer: Pacer
    private var end: CMTime?
    private var problem: String?
    private var reported = false, saidSlow = false
    private struct Job { let slot: Int64; let buffer: CVPixelBuffer; let fresh: Bool; let since: Double }
    private var jobs: [Job] = []              // oldest first
    private var held = 0                      // bytes of the pictures in `jobs`
    private let pictureBytes: Int
    /// Enough for about 4 s of full HD at 30 fps, less on a Mac with little memory.
    private static let room = min(384 << 20, max(128 << 20, Int(ProcessInfo.processInfo.physicalMemory / 16)))
    private var mostJobs = 0, longestWait = 0.0, finishTime = 0.0, newPerSecond: [Int] = []
    private var lastChosen: Int64 = -1
    private var prepared: (numbers: [Int], buffer: CVPixelBuffer)?
    private var lastSlot: Int64 = -1, longestGap: Int64 = 0
    private var written = 0, repeated = 0, paints = 0
    private var paintTime = 0.0, worstPaint = 0.0, writeTime = 0.0, worstWrite = 0.0
    private var lastTick = 0.0, longestStall = 0.0, busySince = 0.0, longestBusy = 0.0, busyTicks = 0
    private var windowStart: Int64 = 0, windowWritten: Int64 = 0

    static var clock: Double { Double(DispatchTime.now().uptimeNanoseconds) / 1_000_000_000 }

    /// The H.264 encoders in Macs stop at 4096 × 2304 pixels; larger pictures are scaled down evenly.
    static func fit(_ size: CGSize) -> CGFloat {
        guard size.width > 0, size.height > 0 else { return 1 }
        return min(1, 4096 / max(size.width, size.height), (4096 * 2304 / (size.width * size.height)).squareRoot())
    }

    static func even(_ value: CGFloat) -> Int { max(2, evenPlace(value)) }

    /// 420v has one colour for two by two pixels, so places in the picture are even too.
    static func evenPlace(_ value: CGFloat) -> Int { max(0, Int(value.rounded()) / 2 * 2) }

    static func settings(_ width: Int, _ height: Int, _ fps: Int, _ kbps: Int) -> [String: Any] {
        let compression: [String: Any] = [
            AVVideoAverageBitRateKey: max(500, kbps) * 1000,
            AVVideoExpectedSourceFrameRateKey: fps,
            AVVideoMaxKeyFrameIntervalKey: fps,          // a key frame every second: fast cutting starts there
            AVVideoMaxKeyFrameIntervalDurationKey: 1,    // also when pictures are missing
            AVVideoAllowFrameReorderingKey: false,
            AVVideoProfileLevelKey: AVVideoProfileLevelH264HighAutoLevel,
        ]
        return [AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: width, AVVideoHeightKey: height, AVVideoCompressionPropertiesKey: compression]
    }

    init(folder: String, width: Int, height: Int, fps: Int, kbps: Int, sources: [PictureSource]) throws {
        url = URL(fileURLWithPath: folder).appendingPathComponent("video.mov")
        self.width = width; self.height = height; self.fps = fps; self.sources = sources
        pacer = Pacer(fps: fps)
        pictureBytes = width * height * 3 / 2
        encoder = EncoderInfo.ask(width, height)
        covered = sources.reduce(0) { $0 + Int($1.place.width) * Int($1.place.height) } >= width * height
        writer = try AVAssetWriter(outputURL: url, fileType: .mov)
        input = AVAssetWriterInput(mediaType: .video, outputSettings: VideoTrack.settings(width, height, fps, kbps))
        input.expectsMediaDataInRealTime = true
        adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: nil)
        guard writer.canAdd(input) else { throw Failure("encoder", "The video encoder refused \(width)×\(height)") }
        writer.add(input)
        writer.movieFragmentInterval = CMTime(value: 10, timescale: 1)   // after a crash all but the last seconds are still there
        guard writer.startWriting() else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video encoder did not start") }
        writer.startSession(atSourceTime: .zero)
    }

    /// A new picture of one source (on `inbox`). Never waits.
    func offer(_ buffer: CVPixelBuffer, at time: CMTime, to index: Int) {
        Pixels.mark(buffer)
        sources[index].offer(buffer, at: time)
        guard !began else { return }
        let times = sources.map { $0.newest }
        guard times.allSatisfy({ $0 != nil }), let first = times.compactMap({ $0 }).max() else { return }
        began = true
        queue.async { [self] in
            origin = first
            lastTick = VideoTrack.clock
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
        let before = written
        // a little behind the clock, so that every picture that belongs to a slot has arrived
        let behind = CMTime(seconds: max(0.02, 2 / Double(fps)), preferredTimescale: 1000)
        fill { CMClockGetTime(CMClockGetHostTimeClock()) - behind }
        lastTick = VideoTrack.clock
        if input.isReadyForMoreMediaData || written > before { busySince = 0 } else {   // it took nothing at all
            busyTicks += 1
            if busySince == 0 { busySince = lastTick }
            longestBusy = max(longestBusy, lastTick - busySince)
            if lastTick - busySince > 10 && problem == nil { problem = "The video encoder does not answer" }
        }
        watch()
    }

    private var fullness: Double { max(Double(jobs.count) / Double(fps * 5), Double(held) / Double(VideoTrack.room)) }

    /// Chooses the pictures that are due and gives the encoder as many as it takes. The clock is read again for each one, because painting
    /// takes time.
    private func fill(_ clock: () -> CMTime) {
        drain()
        if let problem = problem {   // a full disk…: say so at once, the app then saves what there is
            if !reported { reported = true; Output.send(["event": "stopped", "code": "encoder", "message": problem]) }
            return
        }
        while problem == nil && fullness < 1 {
            var limit = clock()
            if let end = end, limit > end { limit = end }
            guard let slot = pacer.take(due: newestSlot(at: limit), fullness: fullness) else { return }
            choose(slot)
            drain()
        }
    }

    /// Takes the picture that was on the screen at this slot.
    private func choose(_ slot: Int64) {
        guard let origin = origin else { return }
        let time = origin + slotTime(slot) + CMTime(value: 1, timescale: CMTimeScale(fps * 2))
        let pictures = sources.compactMap { $0.show(at: time) }
        guard pictures.count == sources.count else { return }
        let numbers = pictures.map { $0.number }
        let fresh = prepared?.numbers != numbers
        guard let buffer = prepare(pictures, numbers) else { return }
        jobs.append(Job(slot: slot, buffer: buffer, fresh: fresh, since: VideoTrack.clock))
        if fresh { held += pictureBytes }
        mostJobs = max(mostJobs, jobs.count)
        lastChosen = slot
        windowWritten += 1
    }

    /// Gives waiting pictures to the encoder, as long as it takes them.
    private func drain() {
        if problem == nil && writer.status == .failed { problem = writer.error?.localizedDescription ?? "The video encoder stopped" }
        while problem == nil, let job = jobs.first, input.isReadyForMoreMediaData {
            jobs.removeFirst()
            if job.fresh { held -= pictureBytes }
            let begin = VideoTrack.clock
            longestWait = max(longestWait, begin - job.since)
            guard adaptor.append(job.buffer, withPresentationTime: slotTime(job.slot)) else { problem = writer.error?.localizedDescription ?? "The video encoder stopped"; return }
            let took = VideoTrack.clock - begin
            writeTime += took; worstWrite = max(worstWrite, took)
            written += 1
            if job.fresh {
                let second = Int(job.slot) / fps
                while newPerSecond.count <= second { newPerSecond.append(0) }
                newPerSecond[second] += 1
            } else { repeated += 1 }
            if lastSlot >= 0 { longestGap = max(longestGap, job.slot - lastSlot) }
            lastSlot = job.slot
        }
    }

    /// The buffer for the encoder. An unchanged picture is not made again.
    private func prepare(_ pictures: [PictureSource.Picture], _ numbers: [Int]) -> CVPixelBuffer? {
        if let prepared = prepared, prepared.numbers == numbers { return prepared.buffer }
        // one source and a hardware encoder that takes it now: straight from the screen to the encoder
        if sources.count == 1 && encoder.hardware && jobs.isEmpty && input.isReadyForMoreMediaData { prepared = (numbers, pictures[0].buffer); return pictures[0].buffer }
        let begin = VideoTrack.clock
        let first = pictures[0].buffer
        if pool == nil { pool = Pixels.pool(width, height, Pixels.format) }
        guard let pool = pool else { return first }
        var output: CVPixelBuffer?
        if sources.count == 1 {
            // a software encoder keeps pictures for a while, others wait for it, and the stream has only 8 buffers: make copies
            output = Pixels.copy(first, pool)
        } else if let all = Pixels.new(pool) {
            // several displays in one picture: each one was captured in its final size
            if !covered { Pixels.fill(all) }
            for (source, content) in zip(sources, pictures) { Pixels.place(content.buffer, into: all, x: Int(source.place.minX), y: Int(source.place.minY)) }
            CVBufferPropagateAttachments(first, all)
            output = all
        }
        guard let made = output else { return nil }
        prepared = (numbers, made)
        let took = VideoTrack.clock - begin
        paints += 1; paintTime += took; worstPaint = max(worstPaint, took)
        return made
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
            // measured with the clock: a sleep of 2 ms can take 7 on a busy Mac. What still waits is written too; a slow Mac needs some seconds
            let begin = VideoTrack.clock
            func more(_ seconds: Double) -> Bool { problem == nil && VideoTrack.clock - begin < seconds }
            while pacer.next <= last && more(45) {
                fill { end }
                if pacer.next <= last { Thread.sleep(forTimeInterval: 0.002) }
            }
            // the last slot is always there: it ends the video
            if lastChosen < last && problem == nil { choose(last) }
            drain()
            while !jobs.isEmpty && more(45) { Thread.sleep(forTimeInterval: 0.002); drain() }
            if jobs.count > 1 {
                Output.log("video: \(jobs.count - 1) pictures given up, the encoder is too slow")
                jobs.removeFirst(jobs.count - 1)
                while !jobs.isEmpty && more(50) { Thread.sleep(forTimeInterval: 0.002); drain() }
            }
            jobs.removeAll(); held = 0
            finishTime = VideoTrack.clock - begin
            sources.forEach { $0.clear() }
            prepared = nil
            return last + 1
        }
        let trouble: String? = queue.sync { self.problem }
        if let trouble = trouble { throw Failure("encoder", trouble) }
        guard writer.status == .writing else { throw Failure("encoder", writer.error?.localizedDescription ?? "The video encoder stopped") }
        input.markAsFinished()
        writer.endSession(atSourceTime: slotTime(slots))   // the last picture stays until then
        let done = DispatchSemaphore(value: 0)
        writer.finishWriting { done.signal() }
        guard done.wait(timeout: .now() + 60) == .success, writer.status == .completed else {
            throw Failure("encoder", writer.error?.localizedDescription ?? "The video file could not be finished")
        }
        return Double(slots) / Double(fps)
    }

    func cancel() {
        queue.sync { timer?.cancel(); timer = nil; jobs.removeAll() }
        if writer.status == .writing { writer.cancelWriting() }
    }

    /// What happened to the pictures, for the log, the tests and the note to the user. Times in milliseconds, clock times in seconds.
    func report(slots: Int64) -> [String: Any] {
        func ms(_ seconds: Double) -> Double { (seconds * 10000).rounded() / 10 }
        return queue.sync { () -> [String: Any] in
            var result: [String: Any] = ["encoder": encoder.id, "hardware": encoder.hardware]
            result["writeMs"] = ms(writeTime / Double(max(1, written))); result["writeMsWorst"] = ms(worstWrite)
            result["busyTicks"] = busyTicks; result["busyMsWorst"] = ms(longestBusy)
            result["paints"] = paints; result["paintMs"] = ms(paintTime / Double(max(1, paints))); result["paintMsWorst"] = ms(worstPaint)
            result["stallMs"] = ms(longestStall)
            result["waitingMost"] = mostJobs; result["waitedMsWorst"] = ms(longestWait); result["finishMs"] = ms(finishTime)
            result["newPerSecond"] = newPerSecond
            result["sources"] = sources.map { $0.report }; result["origin"] = origin?.seconds ?? 0
            result["slots"] = slots; result["written"] = written; result["repeated"] = repeated; result["skipped"] = slots - Int64(written)
            result["longestGap"] = longestGap
            return result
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

        func config(_ width: Int, _ height: Int) -> SCStreamConfiguration {
            let c = SCStreamConfiguration()
            c.width = width; c.height = height
            c.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(fps))
            c.queueDepth = 8
            c.showsCursor = request.bool("cursor")
            c.scalesToFit = true
            c.colorSpaceName = CGColorSpace.sRGB
            // the encoder's own format, no conversion; several displays are put together in it too
            c.pixelFormat = Pixels.format
            c.colorMatrix = CGDisplayStream.yCbCrMatrix_ITU_R_709_2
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
            let c = config(w, h)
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
                    // edges, not sizes, are rounded: displays that touch each other also touch in the video
                    let left = VideoTrack.evenPlace((display.frame.minX - bounds.minX) * k), right = VideoTrack.evenPlace((display.frame.maxX - bounds.minX) * k)
                    let top = VideoTrack.evenPlace((display.frame.minY - bounds.minY) * k), bottom = VideoTrack.evenPlace((display.frame.maxY - bounds.minY) * k)
                    let place = CGRect(x: left, y: top, width: max(2, right - left), height: max(2, bottom - top))
                    jobs.append((Screens.filter(display, in: content, hiding: pid), config(Int(place.width), Int(place.height)), display, place))
                }
            } else {
                let scale = Screens.scale(firstDisplay.displayID)
                var points = CGRect(origin: .zero, size: firstDisplay.frame.size)
                if source == "area" && area.count == 4 { points = points.intersection(CGRect(x: area[0], y: area[1], width: area[2], height: area[3])) }
                guard points.width >= 8, points.height >= 8 else { throw Failure("noDisplay", "The area is outside the display") }
                let k = scale * VideoTrack.fit(CGSize(width: points.width * scale, height: points.height * scale))
                let w = VideoTrack.even(points.width * k), h = VideoTrack.even(points.height * k)
                let c = config(w, h)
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
    static func picture(_ width: Int, _ height: Int, _ left: Int, _ color: CGColor) -> CVPixelBuffer? {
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
        context.fill(CGRect(x: left % width, y: 0, width: 40, height: height))
        return buffer
    }

    /// The colours of the generated screens, red and blue, in sRGB. The checks (MacTests.cs) expect what a player shows to be these.
    static let colors: [(r: Double, g: Double, b: Double)] = [(230, 51, 64), (51, 102, 230)]

    /// A picture as ScreenCaptureKit delivers it for a recording: 420v, BT.709. One colour and a white bar.
    static func screen(_ width: Int, _ height: Int, _ left: Int, _ color: (r: Double, g: Double, b: Double)) -> CVPixelBuffer? {
        guard let pool = Pixels.pool(width, height, Pixels.format), let buffer = Pixels.new(pool) else { return nil }
        let y = (0.2126 * color.r + 0.7152 * color.g + 0.0722 * color.b) / 255
        let cb = (color.b / 255 - y) / 1.8556, cr = (color.r / 255 - y) / 1.5748
        Pixels.fill(buffer, UInt8((16 + 219 * y).rounded()), UInt8((128 + 224 * cb).rounded()), UInt8((128 + 224 * cr).rounded()))
        Pixels.fill(buffer, 235, 128, 128, from: left, to: left + 40)
        return buffer
    }

    /// Like a real screen: every picture shows where the white bar is at that very moment and carries the time it was made, however late
    /// this program gets to run. `rate` new pictures a second for `seconds`; the sound comes from a thread of its own.
    static func record(_ name: String, attempt: Int, into folder: String, places: [CGRect], fps: Int, rate: Int, seconds: Double) throws -> [String: Any] {
        let own = attempt > 1 ? "\(name)-\(attempt)" : name
        let sub = (folder as NSString).appendingPathComponent(own)
        try? FileManager.default.removeItem(atPath: sub)
        try FileManager.default.createDirectory(atPath: sub, withIntermediateDirectories: true)
        // drawn beforehand, so that the test itself costs nothing while it runs; the bar is back at the left after `round` pictures
        let stride = places[0].width > 1000 ? 48 : 8, round = Int(places[0].width) / stride
        var drawn: [[CVPixelBuffer]] = []
        for (index, place) in places.enumerated() {
            var row: [CVPixelBuffer] = []
            for step in 0..<round {
                guard let buffer = screen(Int(place.width), Int(place.height), step * stride, colors[index]) else { throw Failure("failed", "No picture buffer") }
                row.append(buffer)
            }
            drawn.append(row)
        }
        let pictures = drawn
        let size = places.reduce(CGRect.zero) { $0.union($1) }
        let track = try VideoTrack(folder: sub, width: Int(size.width), height: Int(size.height), fps: fps, kbps: size.width > 1000 ? 16000 : 4000, sources: places.map { PictureSource(place: $0) })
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
        result["test"] = name; result["try"] = attempt; result["folder"] = own; result["fps"] = fps; result["rate"] = rate; result["round"] = round; result["stride"] = stride; result["width"] = track.width; result["height"] = track.height
        result["duration"] = duration
        result["begin"] = begin.seconds; result["wall"] = (end - (track.origin ?? begin)).seconds   // how long it really took
        result["feedGapMs"] = (late * 1000).rounded()
        result["audio"] = Recording.summary([sound], origin: track.origin)
        Output.send(result)
        return result
    }

    /// Different pictures that every full second must have with a software encoder. The slowest Mac we test on: 4 slow cores that draw, copy
    /// and encode, and a speed that changes from minute to minute. With a hardware encoder MacTests.cs wants nearly all of them.
    static let enough = ["one": 24, "two": 20, "full": 10]

    /// Right after a build the Mac is still busy: waits until it is calm, at most a minute in all.
    private static var patience = 60.0
    static func calm() {
        let begin = VideoTrack.clock, limit = Double(ProcessInfo.processInfo.activeProcessorCount) * 0.6
        var load = [0.0, 0.0, 0.0]
        getloadavg(&load, 3)
        let before = load[0]
        while load[0] > limit && VideoTrack.clock - begin < patience { Thread.sleep(forTimeInterval: 1); getloadavg(&load, 3) }
        let waited = VideoTrack.clock - begin
        patience = max(0, patience - waited)
        Output.log(String(format: "load %.2f, after %.0f s %.2f (calm: %.2f)", before, waited, load[0], limit))
    }

    /// Up to three tries where only the speed can fail; every one is in the report and all else is checked in every one.
    static func tries(_ name: String, into folder: String, places: [CGRect], fps: Int, rate: Int, seconds: Double) throws -> [[String: Any]] {
        var all: [[String: Any]] = []
        for attempt in 1...3 {
            calm()
            var result = try record(name, attempt: attempt, into: folder, places: places, fps: fps, rate: rate, seconds: seconds)
            result["need"] = enough[name] ?? 0
            all.append(result)
            if name == "easy" {
                let source = (result["sources"] as? [[String: Any]])?.first ?? [:]
                if (result["skipped"] as? Int64 ?? 1) == 0 && (source["pushedOut"] as? Int ?? 1) + (source["passedOver"] as? Int ?? 1) == 0 { break }
            } else {
                let full = (result["newPerSecond"] as? [Int] ?? []).prefix(Int(seconds))
                if result["hardware"] as? Bool ?? false || full.count == Int(seconds) && (full.min() ?? 0) >= enough[name] ?? 0 { break }
            }
        }
        return all
    }

    static func run(_ folder: String) throws {
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        // two recordings at full load: a slow Mac may leave out pictures here, but must do it evenly, keep the time and say so
        var all = try tries("one", into: folder, places: [CGRect(x: 0, y: 0, width: 640, height: 480)], fps: 60, rate: 60, seconds: 3)
        // what this Mac really encodes in a second, the time after the end included
        let managed = Double(all[0]["written"] as? Int ?? 0) / (3 + (all[0]["finishMs"] as? Double ?? 0) / 1000)
        all += try tries("two", into: folder, places: [CGRect(x: 0, y: 0, width: 640, height: 480), CGRect(x: 640, y: 120, width: 320, height: 240)], fps: 60, rate: 60, seconds: 3)
        // a whole screen at the rate the app starts with
        all += try tries("full", into: folder, places: [CGRect(x: 0, y: 0, width: 1920, height: 1080)], fps: 30, rate: 30, seconds: 4)
        // and one that this Mac can carry with room to spare, going by what it just managed: nothing at all may get lost
        let fps = [60, 30, 20].first { Double($0) <= managed * 0.6 } ?? 15
        all += try tries("easy", into: folder, places: [CGRect(x: 0, y: 0, width: 320, height: 480)], fps: fps, rate: fps, seconds: 3)
        let file = URL(fileURLWithPath: folder).appendingPathComponent("report.json")
        try JSONSerialization.data(withJSONObject: all, options: [.prettyPrinted, .sortedKeys]).write(to: file)
    }
}

// MARK: - Which way of encoding works on this Mac

/// Encodes the same generated pictures in several ways, two seconds each in real time, and prints one line for each. It is only for the
/// tests: it shows why the engine encodes the way it does, on every kind of Mac it runs on.
enum EncoderTrial {
    struct Way {
        var name: String
        var writer = false                       // AVAssetWriter, otherwise a compression session of our own
        var limit = Int.max                      // pictures in the session before the first ones came out
        var realTime: Bool? = true
        var delay: Int? = nil                    // MaxFrameDelayCount
        var fast = false                         // PrioritizeEncodingSpeedOverQuality
        var lowLatency = false                   // low-latency rate control
        var expected = true, prepare = true, reorder = false, planar = false
        var width = 640, height = 480, fps = 60
        var flatOut = false                      // as fast as it takes them instead of in real time
    }

    final class Tally: @unchecked Sendable {
        let lock = NSLock()
        var waiting = 0, most = 0, out = 0, bad = 0, first = 0.0, last = 0.0, latency = 0.0, worst = 0.0
        func handed() { lock.lock(); waiting += 1; most = max(most, waiting); lock.unlock() }
        func came(_ since: Double, _ good: Bool, _ begin: Double) {
            let now = VideoTrack.clock
            lock.lock(); defer { lock.unlock() }
            waiting -= 1
            if good { out += 1 } else { bad += 1 }
            if first == 0 { first = now - begin }
            last = now - begin
            latency += now - since; worst = max(worst, now - since)
        }
        var held: Int { lock.lock(); defer { lock.unlock() }; return waiting }
    }

    static func pictures(_ way: Way) throws -> [CVPixelBuffer] {
        let count = 40, color = CGColor(red: 0.2, green: 0.5, blue: 0.4, alpha: 1)
        let pool = way.planar ? Pixels.pool(way.width, way.height, kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange) : nil
        var transfer: VTPixelTransferSession?
        if way.planar { VTPixelTransferSessionCreate(allocator: nil, pixelTransferSessionOut: &transfer) }
        var all: [CVPixelBuffer] = []
        for step in 0..<count {
            guard let drawn = SelfTest.picture(way.width, way.height, step * way.width / count, color) else { throw Failure("failed", "No picture buffer") }
            if let pool = pool, let transfer = transfer, let planar = Pixels.new(pool) {
                VTPixelTransferSessionTransferImage(transfer, from: drawn, to: planar)
                all.append(planar)
            } else { all.append(drawn) }
        }
        return all
    }

    /// Hands over the pictures; `ready` says whether the next one may go now. Returns how many were handed over.
    private static func feed(_ way: Way, _ begin: Double, _ ready: () -> Bool, _ give: (Int) -> Bool) -> Int {
        var given = 0, slot = -1
        let count = way.fps * 2
        while VideoTrack.clock - begin < (way.flatOut ? 4 : 2) {
            let next = way.flatOut ? slot + 1 : Int((VideoTrack.clock - begin) * Double(way.fps))
            if next >= count { break }
            if next > slot && ready() { slot = next; if give(next) { given += 1 } } else { Thread.sleep(forTimeInterval: 0.001) }
        }
        return given
    }

    static func run(_ way: Way, _ folder: String) throws -> [String: Any] {
        let all = try pictures(way)
        var result: [String: Any] = ["way": way.name, "size": "\(way.width)x\(way.height)", "fps": way.fps, "places": way.fps * 2]
        let tally = Tally()
        let begin: Double
        func time(_ slot: Int) -> CMTime { CMTime(value: CMTimeValue(slot), timescale: CMTimeScale(way.fps)) }
        func ms(_ seconds: Double) -> Double { (seconds * 10000).rounded() / 10 }

        if way.writer {
            let url = URL(fileURLWithPath: folder).appendingPathComponent("trial.mov")
            try? FileManager.default.removeItem(at: url)
            let writer = try AVAssetWriter(outputURL: url, fileType: .mov)
            let input = AVAssetWriterInput(mediaType: .video, outputSettings: VideoTrack.settings(way.width, way.height, way.fps, 8000))
            input.expectsMediaDataInRealTime = way.realTime ?? false
            let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: nil)
            writer.add(input)
            guard writer.startWriting() else { throw Failure("encoder", writer.error?.localizedDescription ?? "not started") }
            writer.startSession(atSourceTime: .zero)
            var worst = 0.0
            begin = VideoTrack.clock
            let given = feed(way, begin, { input.isReadyForMoreMediaData }) { slot in
                let since = VideoTrack.clock
                let taken = adaptor.append(all[slot % all.count], withPresentationTime: time(slot))
                worst = max(worst, VideoTrack.clock - since)
                return taken
            }
            let fed = VideoTrack.clock
            input.markAsFinished()
            let done = DispatchSemaphore(value: 0)
            writer.finishWriting { done.signal() }
            let finished = done.wait(timeout: .now() + 6) == .success && writer.status == .completed
            result["handed"] = given; result["written"] = finished ? given : 0
            result["handOverWorstMs"] = ms(worst); result["feedMs"] = ms(fed - begin); result["finishMs"] = ms(VideoTrack.clock - fed)
            if !finished { result["problem"] = writer.error?.localizedDescription ?? "did not finish"; if writer.status == .writing { writer.cancelWriting() } }
            result["perSecond"] = (Double(given) / max(0.001, VideoTrack.clock - begin)).rounded()
            return result
        }

        var wish: [String: Any] = [kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder as String: true]
        if way.lowLatency { wish[kVTVideoEncoderSpecification_EnableLowLatencyRateControl as String] = true }
        var made: VTCompressionSession?
        let status = VTCompressionSessionCreate(allocator: nil, width: Int32(way.width), height: Int32(way.height), codecType: kCMVideoCodecType_H264, encoderSpecification: wish as CFDictionary,
                                                imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &made)
        guard status == noErr, let session = made else { result["problem"] = "not created (\(status))"; return result }
        defer { VTCompressionSessionInvalidate(session) }
        var refused: [String] = []
        func set(_ key: CFString, _ value: CFTypeRef) { if VTSessionSetProperty(session, key: key, value: value) != noErr { refused.append(key as String) } }
        if let realTime = way.realTime { set(kVTCompressionPropertyKey_RealTime, NSNumber(value: realTime)) }
        set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_High_AutoLevel)
        set(kVTCompressionPropertyKey_AllowFrameReordering, NSNumber(value: way.reorder))
        set(kVTCompressionPropertyKey_AverageBitRate, NSNumber(value: 8_000_000))
        set(kVTCompressionPropertyKey_MaxKeyFrameInterval, NSNumber(value: way.fps))
        if way.expected { set(kVTCompressionPropertyKey_ExpectedFrameRate, NSNumber(value: way.fps)) }
        if let delay = way.delay { set(kVTCompressionPropertyKey_MaxFrameDelayCount, NSNumber(value: delay)) }
        if way.fast { set(kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality, NSNumber(value: true)) }
        if way.prepare { VTCompressionSessionPrepareToEncodeFrames(session) }
        var call = 0.0, worstCall = 0.0
        begin = VideoTrack.clock
        let given = feed(way, begin, { tally.held < way.limit }) { slot in
            let since = VideoTrack.clock
            tally.handed()
            let answer = VTCompressionSessionEncodeFrame(session, imageBuffer: all[slot % all.count], presentationTimeStamp: time(slot), duration: .invalid, frameProperties: nil, infoFlagsOut: nil) { status, flags, sample in
                tally.came(since, status == noErr && sample != nil && !flags.contains(.frameDropped), begin)
            }
            let took = VideoTrack.clock - since
            call += took; worstCall = max(worstCall, took)
            return answer == noErr
        }
        let fed = VideoTrack.clock
        let outBefore = given - tally.held, mostBefore = tally.most
        // with a time limit: a session that hangs must not stop the test
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global().async { VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid); done.signal() }
        if done.wait(timeout: .now() + 6) != .success { result["problem"] = "did not finish" }
        tally.lock.lock(); defer { tally.lock.unlock() }
        result["handed"] = given; result["written"] = tally.out; result["dropped"] = tally.bad
        result["outBeforeEnd"] = outBefore; result["mostHeld"] = mostBefore
        result["firstOutputMs"] = ms(tally.first); result["latencyMs"] = ms(tally.latency / Double(max(1, tally.out + tally.bad))); result["latencyWorstMs"] = ms(tally.worst)
        result["handOverMs"] = ms(call / Double(max(1, given))); result["handOverWorstMs"] = ms(worstCall)
        result["feedMs"] = ms(fed - begin); result["finishMs"] = ms(VideoTrack.clock - fed)
        result["perSecond"] = (Double(tally.out) / max(0.001, tally.last)).rounded()
        if !refused.isEmpty { result["refused"] = refused }
        return result
    }

    static func all(_ folder: String) throws {
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        let info = EncoderInfo.ask(1920, 1080)
        Output.send(["encoder": info.id, "hardware": info.hardware, "cores": ProcessInfo.processInfo.activeProcessorCount])
        let ways: [Way] = [
            Way(name: "AVAssetWriter, real time (the engine)", writer: true),
            Way(name: "AVAssetWriter, not real time", writer: true, realTime: false),
            Way(name: "AVAssetWriter, real time, again", writer: true),
            Way(name: "AVAssetWriter, not real time, again", writer: true, realTime: false),
            Way(name: "session, at most 3 (the version that failed)", limit: 3),
            Way(name: "session, no limit"),
            Way(name: "session, no limit, 420v", planar: true),
            Way(name: "session, no limit, real time off", realTime: false),
            Way(name: "session, no limit, real time not set", realTime: nil),
            Way(name: "session, no limit, reordering", reorder: true),
            Way(name: "session, no limit, speed first", fast: true),
            Way(name: "session, no limit, no expected rate", expected: false),
            Way(name: "session, no limit, not prepared", prepare: false),
            Way(name: "session, no limit, delay 0", delay: 0),
            Way(name: "session, no limit, delay 2", delay: 2),
            Way(name: "session, at most 3, delay 0", limit: 3, delay: 0),
            Way(name: "session, no limit, low latency", lowLatency: true),
            Way(name: "AVAssetWriter, full HD", writer: true, width: 1920, height: 1080, fps: 30),
            Way(name: "AVAssetWriter, full HD, 420v", writer: true, planar: true, width: 1920, height: 1080, fps: 30),
            Way(name: "AVAssetWriter, full HD, 420v, not real time", writer: true, realTime: false, planar: true, width: 1920, height: 1080, fps: 30),
            Way(name: "AVAssetWriter, full HD, 420v, again", writer: true, planar: true, width: 1920, height: 1080, fps: 30),
            Way(name: "AVAssetWriter, full HD, 420v, not real time, again", writer: true, realTime: false, planar: true, width: 1920, height: 1080, fps: 30),
            Way(name: "session, no limit, full HD", width: 1920, height: 1080, fps: 30),
            Way(name: "AVAssetWriter, full HD, as fast as it can", writer: true, width: 1920, height: 1080, fps: 60, flatOut: true),
            Way(name: "session, no limit, full HD, as fast as it can", limit: 60, width: 1920, height: 1080, fps: 60, flatOut: true),
        ]
        for way in ways {
            do { Output.send(try run(way, folder)) } catch { Output.send(["way": way.name, "problem": Failure.from(error).message]) }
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
        if arguments.count == 3 && (arguments[1] == "--selftest" || arguments[1] == "--encoders") {
            do {
                if arguments[1] == "--selftest" { try SelfTest.run(arguments[2]) } else { try EncoderTrial.all(arguments[2]) }
                exit(0)
            } catch {
                Output.log("test: \(Failure.from(error).message)")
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
