import Foundation

struct ReplayStepFailure: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

struct ReplayTick {
    let index: Int
    let delta: Double
    let buttons: InputBridgeButtons
    let start, end: ReceiverGroundTruthSample
    let fraction: Double
}

/// Sample buttons at the start of a simulation tick and the recorded hero pose at its end.
/// Camera coordinates are used exclusively by the scorer after vision has produced a pose.
struct ReplayStepTimeline {
    private let poses: [RecordedGroundTruthSample]
    private let events: [RecordedInputPathEvent]
    let duration: Double
    private var event = 0, pose = 0
    private var held = InputBridgeButtons()
    private(set) var index = 0

    init(path: RecordedInputPath) throws {
        guard GameControlForwarder.isValidPlaybackPath(path) else { throw ReplayStepFailure("Invalid replay recording.") }
        poses = path.groundTruthTrace.filter { $0.sample.heroAvailable && !$0.sample.sceneName.isEmpty }
        guard !poses.isEmpty else { throw ReplayStepFailure("Step replay needs recorded Knight positions.") }
        guard !path.events.contains(where: { $0.button.bridgeButton.rawValue > 511 }) else {
            throw ReplayStepFailure("This receiver's controlled-frame protocol cannot replay the recorded ability buttons.")
        }
        duration = path.duration
        events = path.events
    }

    mutating func next() throws -> ReplayTick? {
        let begin = Double(index) / 30
        guard begin < duration - 1e-8 else { return nil }
        let finish = min(Double(index + 1) / 30, duration)
        while event < events.count && events[event].offset <= begin {
            let value = events[event]
            if value.transition == .pressed { held.insert(value.button.bridgeButton) }
            else { held.remove(value.button.bridgeButton) }
            event += 1
        }
        while pose + 1 < poses.count && poses[pose + 1].offset <= finish { pose += 1 }
        let a = poses[pose]
        let b = finish <= a.offset ? a : poses[min(pose + 1, poses.count - 1)]
        guard a.sample.sceneName == b.sample.sceneName else {
            throw ReplayStepFailure("A controlled tick cannot interpolate across a room change.")
        }
        let weight = b.offset > a.offset ? min(1, max(0, (finish - a.offset) / (b.offset - a.offset))) : 0
        defer { index += 1 }
        return ReplayTick(index: index, delta: finish - begin, buttons: held,
                          start: a.sample, end: b.sample, fraction: weight)
    }

    var isAtEnd: Bool { Double(index) / 30 >= duration - 1e-8 }
}

struct ControlledFrameCommand: Encodable {
    let version = 2, type = "controlledFrame"
    let sessionID, commandID: UUID
    let sequence: UInt64
    let kind: String
    let deltaSeconds: Double
    let heldButtons: UInt16
    let pose: ReceiverPlayerPoseCommand?

    init(sessionID: UUID, sequence: UInt64, tick: ReplayTick?) {
        self.sessionID = sessionID
        self.sequence = sequence
        commandID = UUID()
        kind = tick == nil ? "end" : "advance"
        heldButtons = tick?.buttons.rawValue ?? 0
        deltaSeconds = tick?.delta ?? 0
        pose = tick.map { ReceiverPlayerPoseCommand(sessionID: sessionID, sequence: sequence, sample: $0.start,
                                                    towards: $0.end, fraction: $0.fraction) }
    }
}

struct ControlledFrameAck: Decodable {
    let version: Int
    let sessionID, commandID: UUID
    let accepted: Bool
    let unityFrame: Int64
    let deltaSeconds: Double
    let failure: String?

    func validate(for command: ControlledFrameCommand) throws {
        guard accepted, version == command.version, sessionID == command.sessionID, commandID == command.commandID,
              unityFrame >= 0, deltaSeconds.isFinite, abs(deltaSeconds - command.deltaSeconds) < 0.00001 else {
            throw ReplayStepFailure(failure ?? "The receiver rejected the controlled frame or advanced the wrong interval.")
        }
    }
}

struct ReplayStepScore: Codable {
    let commandID: UUID
    let unityFrame: Int64
    let cameraErrorPixels, processingMilliseconds: Double

    func check() throws {
        guard cameraErrorPixels.isFinite, cameraErrorPixels <= 5 else {
            throw ReplayStepFailure(String(format: "Camera error %.2f px exceeds 5 px.", cameraErrorPixels))
        }
        guard processingMilliseconds.isFinite, processingMilliseconds <= 1000.0 / 30 else {
            throw ReplayStepFailure(String(format: "Frame processing %.2f ms exceeds 33.33 ms.", processingMilliseconds))
        }
    }
}

struct ReplayStepReport: Codable {
    let sourcePathID: UUID
    let second: Int
    var frames = [ReplayStepScore]()
    var endCheckpoint: RecordedGameCheckpoint?
    var failure: String?
}

enum ReplayStepPhase {
    case restoring, checking, paused, passed, failed
}

protocol ControlledReplayReceiver: AnyObject {
    var controlledPauseIsReady: Bool { get }
    func advanceControlledReplay(_ tick: ReplayTick?) async throws -> ControlledFrameAck
    func capturePlayerCheckpoint(controlledStep: Bool,
                                 completion: @escaping (RecordedGameCheckpoint?, String?) -> Void) -> Bool
    func restorePlayerCheckpoint(_ checkpoint: RecordedGameCheckpoint, controlledStep: Bool,
                                 completion: @escaping (Bool, String?) -> Void) -> Bool
}

extension GameControlForwarder: ControlledReplayReceiver {}

protocol ControlledReplayMeasurements: AnyObject {
    var hasAlignedFrame: Bool { get }
    func score(for ack: ControlledFrameAck) -> ReplayStepScore?
}

extension PlaybackDivergenceMonitor: ControlledReplayMeasurements {}

@MainActor
final class ControlledReplaySession {
    private var timeline: ReplayStepTimeline
    private let sourceID: UUID
    private let startCheckpoint: RecordedGameCheckpoint
    private let directory: URL
    private let progressFile: URL
    private let resumeSecond: Int
    private let controls: ControlledReplayReceiver
    private let monitor: ControlledReplayMeasurements
    private let restored: @MainActor () async -> Void
    private let present: (String, ReplayStepPhase) -> Void
    private var task: Task<Void, Never>?
    private var canAdvance = true

    init(path: RecordedInputPath, directory: URL, progressRoot: URL, restart: Bool,
         controls: ControlledReplayReceiver, monitor: ControlledReplayMeasurements,
         restored: @escaping @MainActor () async -> Void = {},
         present: @escaping (String, ReplayStepPhase) -> Void) throws {
        timeline = try ReplayStepTimeline(path: path)
        guard let checkpoint = path.startCheckpoint else { throw ReplayStepFailure("Step replay needs a start checkpoint.") }
        startCheckpoint = checkpoint
        sourceID = path.id
        self.directory = directory
        self.controls = controls
        self.monitor = monitor
        self.restored = restored
        self.present = present
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: progressRoot, withIntermediateDirectories: true)
        progressFile = progressRoot.appendingPathComponent(path.id.uuidString + ".json")
        // Rebuild the visual tracker's state from the recorded start. This pointer
        // determines where to pause, never which frames receive a passing score.
        if restart || !FileManager.default.fileExists(atPath: progressFile.path) {
            resumeSecond = 0
        } else {
            let count = try JSONDecoder().decode(Int.self, from: Data(contentsOf: progressFile))
            resumeSecond = min(max(0, count), Int(ceil(path.duration)) - 1)
        }
        if restart { try saveProgress(0) }
    }

    func cancel() {
        task?.cancel()
        task = nil
        canAdvance = false
    }

    func advance() {
        guard canAdvance, task == nil else { return }
        task = Task { [weak self] in await self?.run() }
    }

    private func saveProgress(_ count: Int) throws {
        try JSONEncoder().encode(count).write(to: progressFile, options: .atomic)
    }

    private func checkpoint() async throws -> RecordedGameCheckpoint {
        try await withCheckedThrowingContinuation { reply in
            let requested = controls.capturePlayerCheckpoint(controlledStep: true) { value, issue in
                guard let value, value.sceneMasks != nil else {
                    reply.resume(throwing: ReplayStepFailure(issue ?? "The receiver did not return scene-mask checkpoint data."))
                    return
                }
                reply.resume(returning: value)
            }
            if !requested { reply.resume(throwing: ReplayStepFailure("The paused game could not capture a checkpoint.")) }
        }
    }

    private func run() async {
        defer { task = nil }
        repeat {
            let second = timeline.index / 30
            if second == 0 { present("Restoring the paused game…", .restoring) }
            else { presentChecking(second) }
            guard await runSecond(second), !Task.isCancelled else { return }
            canAdvance = !timeline.isAtEnd
            if second >= resumeSecond || !canAdvance {
                present(canAdvance ? "Second \(second + 1) passed. Game paused." : "Replay passed. Game paused.",
                        canAdvance ? .paused : .passed)
                return
            }
        } while !Task.isCancelled
    }

    private func presentChecking(_ second: Int) {
        present(second < resumeSecond ? "Rechecking second \(second + 1)…" : "Checking second \(second + 1)…", .checking)
    }

    private func restoreStart() async throws {
        let _: Bool = try await until("The receiver did not pause the game.") { controls.controlledPauseIsReady ? true : nil }
        try await withCheckedThrowingContinuation { (reply: CheckedContinuation<Void, Error>) in
            let requested = controls.restorePlayerCheckpoint(startCheckpoint, controlledStep: true) { success, failure in
                if success { reply.resume() }
                else { reply.resume(throwing: ReplayStepFailure(failure ?? "The receiver could not restore the start checkpoint.")) }
            }
            if !requested { reply.resume(throwing: ReplayStepFailure("The paused receiver rejected the start checkpoint.")) }
        }
        try Task.checkCancellation()
        await restored()
        try Task.checkCancellation()
    }

    private func runSecond(_ second: Int) async -> Bool {
        var report = ReplayStepReport(sourcePathID: sourceID, second: second)
        do {
            if second == 0 {
                try await restoreStart()
                presentChecking(second)
                let _: Bool = try await until("No aligned visual frame arrived from the paused game.") {
                    self.controls.controlledPauseIsReady && self.monitor.hasAlignedFrame ? true : nil
                }
                let start = try await checkpoint()
                try Task.checkCancellation()
                try JSONEncoder().encode(start).write(to: directory.appendingPathComponent("start.json"), options: .atomic)
            }
            while !timeline.isAtEnd && timeline.index / 30 == second {
                try Task.checkCancellation()
                guard let tick = try timeline.next() else { break }
                let ack = try await controls.advanceControlledReplay(tick)
                let score = try await until("No exact rendered frame arrived for tick \(tick.index).") { self.monitor.score(for: ack) }
                report.frames.append(score)
                try score.check()
            }
        } catch {
            if Task.isCancelled { return false }
            report.failure = error.localizedDescription
        }
        guard !Task.isCancelled else { return false }
        do {
            // The receiver neutralizes held input and restores its simulation clock at the boundary.
            _ = try await controls.advanceControlledReplay(nil)
            if report.failure == nil { report.endCheckpoint = try await checkpoint() }
        } catch {
            report.failure = report.failure ?? error.localizedDescription
        }
        guard !Task.isCancelled else { return false }
        do {
            let file = String(format: "second-%04d.json", second + 1)
            try InputPathStore.diagnosticEncoder().encode(report).write(to: directory.appendingPathComponent(file), options: .atomic)
            if report.failure != nil || second >= resumeSecond { try saveProgress(report.failure == nil ? second + 1 : second) }
        } catch {
            canAdvance = false
            present("Could not save step evidence. " + error.localizedDescription, .failed)
            return false
        }
        if let failure = report.failure {
            canAdvance = false
            present("Second \(second + 1), measured \(report.frames.count) frames. " + failure, .failed)
            return false
        }
        return true
    }

    private func until<T>(_ failure: String, _ read: () -> T?) async throws -> T {
        let deadline = ProcessInfo.processInfo.systemUptime + 8
        while ProcessInfo.processInfo.systemUptime < deadline {
            try Task.checkCancellation()
            if let value = read() { return value }
            try await Task.sleep(nanoseconds: 5_000_000)
        }
        throw ReplayStepFailure(failure)
    }
}
