import Foundation

/// The same authored path supplies Gym guidance in both observation domains.
final class GymHackerPath {
    private let source: BotHackerObservationSource
    private let document: GroundTruthLineDocument
    private let paths: AtlasPathMap
    private var previousRoom: String?
    private let objective: CGPoint?
    private(set) var objectiveReachable = false

    init(labels: URL, connections: URL? = nil, objective: CGPoint? = nil) throws {
        self.objective = objective
        let ground = BotHumanGroundTerrainCache()
        ground.update(document: try GroundTruthLineStore(url: labels).load())
        source = BotHackerObservationSource(ground: ground)
        document = ground.snapshot
        paths = AtlasPathMap(store: AtlasPathConnectionStore(file: connections))
    }

    static func fromEnvironment(labels: URL) throws -> GymHackerPath {
        let env = ProcessInfo.processInfo.environment
        let connections = env["HKV_ATLAS_PATH_CONNECTIONS"].map { URL(fileURLWithPath: $0) }
        var objective: CGPoint?
        if env["HKV_GYM_EXIT_X"] != nil || env["HKV_GYM_EXIT_Y"] != nil {
            guard let x = env["HKV_GYM_EXIT_X"], let y = env["HKV_GYM_EXIT_Y"],
                  let px = Double(x), let py = Double(y), px.isFinite, py.isFinite else {
                throw BotRuntimeError.incompatible("Invalid fixed Gym exit objective.")
            }
            objective = CGPoint(x: px, y: py)
        }
        return try GymHackerPath(labels: labels, connections: connections, objective: objective)
    }

    func interrupt() {
        if let previousRoom { paths.interrupt(room: previousRoom) }
        previousRoom = nil
        objectiveReachable = false
    }

    func observe(_ sample: ReceiverGroundTruthSample, ticks: Int, direction: Int, frameSize: CGSize? = nil, waypoint: AtlasWaypoint? = nil) -> BotObservation? {
        let t = Double(ticks) / 60
        let size = frameSize ?? CGSize(width: sample.projectionPixelWidth ?? 0, height: sample.projectionPixelHeight ?? 0)
        guard var row = source.makeObservation(sample, size: size, timestamp: t, observedAt: t, generation: 1,
                                                drive: direction, availableAt: t),
              let camera = GroundTruthCameraTransform(sample: sample, observedAt: t, frameSize: size) else {
            if let previousRoom { paths.interrupt(room: previousRoom) }
            previousRoom = nil
            return nil
        }
        let point = HackerAtlasCameraPlacement.cameraPosition(camera)
        let key = "scene/" + camera.sceneName
        if let previousRoom, previousRoom != key { paths.interrupt(room: previousRoom) }
        previousRoom = key
        paths.setAuthored(room: key, calibration: .init(scene: camera.sceneName, origin: .zero,
            scale: .init(x: camera.pixelsPerWorldUnitX, y: camera.pixelsPerWorldUnitY)), document: document)
        var objectivePlaced = objective == nil
        if let objective, camera.sceneName == "Tutorial_01" {
            objectivePlaced = paths.setFixedObjective(room: key, world: objective)
        }
        paths.observe(room: key, camera: CGPoint(x: point.x-size.width/2, y: point.y-size.height/2),
                      width: size.width, row: &row, grounded: sample.grounded, waypoint: waypoint)
        if objective != nil && camera.sceneName != "Tutorial_01" {
            row.roadHint = nil
            row.policyScene?.routes.removeAll { !$0.hint.frontier }
            row.pathProgress = nil
            row.pathAlignment = nil
        }
        objectiveReachable = objective == nil || (objectivePlaced && !paths.hasUnroutedObjective(room: key))
        row.hackerPathVersion = 1
        return row
    }
}

/// Headless play has the same mod camera and actors as Hacker capture. Each encoder
/// serves one episode and builds its own map of camera footprints in room coordinates.
enum HackerGymEncoder {
    private struct Frame: Decodable {
        let sample: ReceiverGroundTruthSample
        let waypoint: AtlasWaypoint?
        let previous: [Int]
        let health, ticks: Int
    }

    static func run(_ arguments: [String]) throws {
        if arguments.count == 3, arguments[0] == "verify" {
            struct Fixture: Decodable { let inputs, logits: [[Float]]; let actions: [[Int]] }
            let policy = try BotNativePolicy.load(from: URL(fileURLWithPath: arguments[1]))
            let fixture = try JSONDecoder().decode(Fixture.self, from: Data(contentsOf: URL(fileURLWithPath: arguments[2])))
            guard !fixture.inputs.isEmpty, fixture.actions.count == fixture.inputs.count,
                  fixture.logits.count == fixture.inputs.count else { throw BotRuntimeError.incompatible("Empty parity fixture.") }
            for i in fixture.inputs.indices {
                let logits = try policy.logits(for: fixture.inputs[i])
                guard logits.count == fixture.logits[i].count, zip(logits, fixture.logits[i]).allSatisfy({ abs($0 - $1) < 0.001 }),
                      try BotNativePolicy.action(from: logits).values == fixture.actions[i] else {
                    throw BotRuntimeError.incompatible("Hacker Gym native export disagrees with the training policy.")
                }
            }
            return
        }
        guard (2...3).contains(arguments.count), let version = Int(arguments[0]),
              BotObservationContract.policyNames(for: version) != nil else {
            throw BotRuntimeError.incompatible("Expected the checkpoint observation version and ground labels path.")
        }
        let path = try GymHackerPath.fromEnvironment(labels: URL(fileURLWithPath: arguments[1]))
        var history = BotObservationHistory(), blockades = BotBlockadeVisit()
        var covered = Set<BotHackerAtlasCoverage.Cell>()
        var origin: CGPoint?
        let env = ProcessInfo.processInfo.environment
        let directional = env["HKV_GYM_TRAVERSE_FRAME"] == "1"
        guard let trainingFrame = TraverseInputFrame(rawValue: env["HKV_GYM_INPUT_FRAME"] ?? "routeRelative") else {
            throw BotRuntimeError.incompatible("Unknown motor coordinate frame.")
        }
        let policy = try env["HKV_GYM_EVALUATION_ACTOR"].map {
            $0 == "bundled" ? try BotNativePolicy.waypointTraverse.get() : try BotNativePolicy.load(from: URL(fileURLWithPath: $0))
        }
        if directional && ![14, 17].contains(version) || policy.map({ !directional || $0.document.observationSchemaVersion != version }) == true {
            throw BotRuntimeError.incompatible("The native Traverse actor and observation schema must match.")
        }
        let inputFrame = policy?.document.traverseInputFrame ?? trainingFrame
        var decoder = BotTraverseDecoder(seed: UInt64(env["HKV_GYM_EVALUATION_SEED"] ?? "") ?? 0)
        var previousTime: Double?
        var mirrored = false
        var previousGoal: AtlasWaypoint?
        while let line = readLine() {
            let frame = try JSONDecoder().decode(Frame.self, from: Data(line.utf8))
            let sample = frame.sample, t = Double(frame.ticks) / 60
            if previousGoal != frame.waypoint {
                history.reset(); decoder.reset(); previousTime = nil; mirrored = false
                previousGoal = frame.waypoint
            }
            let action = try BotAction(values: frame.previous)
            let direction = Int(action.previousFeatures[0])
            let size = CGSize(width: sample.projectionPixelWidth ?? 0, height: sample.projectionPixelHeight ?? 0)
            var response: [String: Any] = ["issues": ["missing-camera"]]
            if var row = path.observe(sample, ticks: frame.ticks, direction: direction, waypoint: frame.waypoint),
               let camera = GroundTruthCameraTransform(sample: sample, observedAt: t, frameSize: size) {
                let point = HackerAtlasCameraPlacement.cameraPosition(camera)
                if origin == nil { origin = point }
                let pose = CGPoint(x: point.x - (origin?.x ?? point.x), y: point.y - (origin?.y ?? point.y))
                let cell = BotAtlasCoverage.cellSize
                // As in the tile compositor, a grid cell is known when its center is inside the frame.
                for y in Int(ceil(pose.y / cell - 0.5))..<Int(ceil((pose.y + size.height) / cell - 0.5)) {
                    for x in Int(ceil(pose.x / cell - 0.5))..<Int(ceil((pose.x + size.width) / cell - 0.5)) {
                        covered.insert(.init(x: x, y: y))
                    }
                }
                row.atlasView = BotAtlasCoverage.frontiers(pose: pose, width: size.width, height: size.height,
                    covered: covered.count, earned: 0, revision: frame.ticks, health: frame.health) {
                        covered.contains(.init(x: $0, y: $1))
                    }
                row.blockade = blockades.observe(row, pose: row.blockadePose, direction: direction)
                response = ["issues": row.issues, "pathReachable": path.objectiveReachable]
                if let progress = row.pathProgress { response["pathProgress"] = progress }
                if let alignment = row.pathAlignment { response["pathAlignment"] = alignment }
                let scene = row.policyScene
                let route = scene?.routes.first { $0.hint == row.roadHint }
                if let goal = frame.waypoint {
                    guard let measure = scene?.manualWaypoint, measure.point == goal, measure.hasFloor,
                          let pos = scene?.navigationPosition, pos.chart == "scene/" + goal.scene else {
                        response["issues"] = ["unmeasured-waypoint-floor"]
                        try write(response)
                        history.reset(); decoder.reset(); previousTime = nil; mirrored = false
                        continue
                    }
                    let distance = pos.feet.distance(measure.ground)
                    response["waypointRadiusPx"] = pos.arrivalRadius
                    response["waypointDistancePx"] = distance
                    response["groundedAtWaypoint"] = scene?.grounded == true && distance <= pos.arrivalRadius
                    response["pathReachable"] = route != nil || response["groundedAtWaypoint"] as? Bool == true
                    if route == nil && response["groundedAtWaypoint"] as? Bool != true {
                        response["issues"] = ["no-waypoint-route"]
                        try write(response)
                        history.reset(); decoder.reset(); previousTime = nil; mirrored = false
                        continue
                    }
                }
                if let input = history.input(row, previousAction: action, now: t, schema: version) {
                    var values = input
                    if directional {
                        mirrored = TraverseReflection.shouldReflect(hint: row.roadHint, at: t, previousTime: previousTime,
                                                                   mirrored: mirrored, frame: inputFrame)
                        previousTime = t
                        if mirrored { values = TraverseReflection.input(input, version: version) }
                        response["mirrored"] = mirrored
                        response["frontier"] = row.roadHint?.frontier == true
                        if let policy {
                            response["physicalAction"] = try decoder.action(policy: policy, input: input, row: row, route: route).values
                            response["decoderSampling"] = decoder.sampling
                            response["hasNavigationPosition"] = scene?.navigationPosition != nil
                        }
                    }
                    response["input"] = values.withUnsafeBytes { Data($0).base64EncodedString() }
                }
            } else { history.reset(); decoder.reset(); previousTime = nil; mirrored = false }
            try write(response)
        }
    }

    private static func write(_ response: [String: Any]) throws {
        let output = try JSONSerialization.data(withJSONObject: response)
        FileHandle.standardOutput.write(output + Data([10]))
    }
}
