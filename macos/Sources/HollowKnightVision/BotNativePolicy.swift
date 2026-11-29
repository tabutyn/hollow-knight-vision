import Accelerate
import CryptoKit
import Foundation

enum BotRuntimeError: LocalizedError {
    case incompatible(String)
    var errorDescription: String? {
        switch self { case .incompatible(let message): message }
    }
}

struct BotAction: Equatable, Codable {
    let values: [Int]
    private var extraButtons: InputBridgeButtons?
    static let neutral = try! BotAction(values: [0, 0, 0, 0])
    init(values: [Int]) throws {
        let sizes = values.count == 4 ? BotObservationContract.actionSizes : BotObservationContract.traverseActionSizes
        guard values.count == sizes.count, zip(values, sizes).allSatisfy({ $0.0 >= 0 && $0.0 < $0.1 })
        else { throw BotRuntimeError.incompatible("Invalid bot action.") }
        self.values = values
        if values.count > 4 {
            let abilities: [InputBridgeButtons] = [.actionA, .quickCast, .dash, .superDash, .dreamNail]
            var extended = InputBridgeButtons()
            for (pressed, button) in zip(values.dropFirst(4), abilities) where pressed == 1 { extended.insert(button) }
            extraButtons = extended.isEmpty ? nil : extended
        }
    }
    init(buttons: InputBridgeButtons) {
        let move = buttons.contains(.left) ? 1 : buttons.contains(.right) ? 2 : 0
        let aim = buttons.contains(.up) ? 1 : buttons.contains(.down) ? 2 : 0
        values = [move, aim, buttons.contains(.actionZ) ? 1 : 0, buttons.contains(.actionX) ? 1 : 0]
        let extra = buttons.subtracting([.directional, .actionX, .actionZ])
        extraButtons = extra.isEmpty ? nil : extra
    }
    var buttons: InputBridgeButtons {
        var result = extraButtons ?? InputBridgeButtons()
        if values[0] == 1 { result.insert(.left) }
        if values[0] == 2 { result.insert(.right) }
        if values[1] == 1 { result.insert(.up) }
        if values[1] == 2 { result.insert(.down) }
        if values[2] == 1 { result.insert(.actionZ) }
        if values[3] == 1 { result.insert(.actionX) }
        return result
    }
    var previousFeatures: [Float] {
        [values[0] == 0 ? 0 : values[0] == 1 ? -1 : 1,
         values[1] == 0 ? 0 : values[1] == 1 ? 1 : -1, Float(values[2]), Float(values[3])]
    }
    var displayName: String {
        var parts = [String]()
        if values[0] != 0 { parts.append(values[0] == 1 ? "Left" : "Right") }
        if values[1] != 0 { parts.append(values[1] == 1 ? "Up" : "Down") }
        if values[2] != 0 { parts.append("Jump") }
        if values[3] != 0 { parts.append("Attack") }
        if let extraButtons { parts += RecordedGameButton.allCases.filter { extraButtons.contains($0.bridgeButton) }.map(\.rawValue) }
        return parts.isEmpty ? "Neutral" : parts.joined(separator: " + ")
    }
}

struct BotRuntimeLayer: Codable {
    let inputSize: Int
    let outputSize: Int
    let activation: String
    let weights: [Float] // row-major, PyTorch Linear [output, input]
    let biases: [Float]
}

struct BotRuntimePolicyDocument: Codable {
    let schemaVersion: Int
    let observationSchemaVersion: Int
    let modelName: String
    let featureNames: [String]
    let historyLength: Int
    let actionSizes: [Int]
    let sourceCheckpointSHA256: String
    let layers: [BotRuntimeLayer]
    var supportsMaskedKnight: Bool? = nil
    var recoveryManeuver: BotRecoveryManeuver? = nil
    var pitPolicy: BotPitPolicy? = nil
    var atlasPolicy: BotAtlasDirectionPolicy? = nil
    var trainedOnCombat: Bool? = nil
    var inputColumns: [Int]? = nil
    var traverseInputFrame: TraverseInputFrame? = nil
}

struct BotNativePolicy {
    let document: BotRuntimePolicyDocument
    init(document: BotRuntimePolicyDocument) throws {
        guard let names = BotObservationContract.policyNames(for: document.observationSchemaVersion),
              document.featureNames == names,
              document.historyLength == BotObservationContract.historyLength,
              [BotObservationContract.actionSizes, BotObservationContract.traverseActionSizes].contains(document.actionSizes),
              (1...4).contains(document.layers.count)
        else { throw BotRuntimeError.incompatible("The bot model uses a different observation contract.") }
        if document.traverseInputFrame != nil,
           ![BotObservationContract.nearestGeometryPolicyVersion, BotObservationContract.cameraVelocityPolicyVersion].contains(document.observationSchemaVersion) ||
            document.actionSizes != BotObservationContract.traverseActionSizes {
            throw BotRuntimeError.incompatible("The motor coordinate frame requires nine-control Traverse.")
        }
        let inputs = try Self.inputWidth(version: document.schemaVersion, columns: document.inputColumns,
                                         rawWidth: names.count * document.historyLength)
        try Self.validate(document.layers, inputs: inputs,
                          outputs: document.actionSizes.reduce(0, +),
                          maximumWidth: document.observationSchemaVersion == BotObservationContract.landingGeometryPolicyVersion
                            ? 512 + BotLandingGeometry.names.count : 512)
        if let pit = document.pitPolicy {
            guard pit.schemaVersion == 1, document.recoveryManeuver == nil else {
                throw BotRuntimeError.incompatible("Invalid learned pit policy contract.")
            }
            try Self.validate(pit.layers, inputs: 8, outputs: 5)
        }
        if let atlas = document.atlasPolicy {
            guard atlas.schemaVersion == 1 else { throw BotRuntimeError.incompatible("Unknown Atlas policy version.") }
            try Self.validate(atlas.layers, inputs: 8, outputs: 3)
        }
        self.document = document
    }

    static func inputWidth(version: Int, columns: [Int]?, rawWidth: Int) throws -> Int {
        if version == 1, columns == nil { return rawWidth }
        guard version == 2, let columns, !columns.isEmpty,
              columns.allSatisfy({ (0..<rawWidth).contains($0) }),
              zip(columns, columns.dropFirst()).allSatisfy({ $0 < $1 }) else {
            throw BotRuntimeError.incompatible("Invalid policy input layout.")
        }
        return columns.count
    }

    static func validate(_ layers: [BotRuntimeLayer], inputs: Int, outputs: Int, maximumWidth: Int = 512) throws {
        guard (1...4).contains(layers.count) else { throw BotRuntimeError.incompatible("Invalid bot network depth.") }
        var expected = inputs
        for (index, layer) in layers.enumerated() {
            let final = index == layers.count - 1
            guard layer.inputSize == expected, (1...maximumWidth).contains(layer.outputSize),
                  layer.weights.count == layer.inputSize * layer.outputSize,
                  layer.biases.count == layer.outputSize,
                  layer.weights.allSatisfy(\.isFinite), layer.biases.allSatisfy(\.isFinite),
                  layer.activation == (final ? "linear" : "tanh")
            else { throw BotRuntimeError.incompatible("The bot model has invalid network parameters.") }
            expected = layer.outputSize
        }
        guard expected == outputs else {
            throw BotRuntimeError.incompatible("The bot model has incompatible controls.")
        }
    }

    static var defaultModelDirectory: URL {
        (try? BotModelStore().activeDirectory()) ?? BotModelStore().models.appendingPathComponent("v1")
    }

    static func load(from directory: URL) throws -> Self {
        struct RuntimeManifest: Decodable {
            let schemaVersion: Int
            let policyFile: String
            let policySHA256: String
            let sourceCheckpointSHA256: String
        }
        let manifest = try JSONDecoder().decode(RuntimeManifest.self,
            from: Data(contentsOf: directory.appendingPathComponent("runtime-manifest.json")))
        guard manifest.schemaVersion == 1, manifest.policyFile == "runtime-policy.json" else {
            throw BotRuntimeError.incompatible("The bot runtime manifest is incompatible.")
        }
        let url = directory.appendingPathComponent(manifest.policyFile)
        let size = try url.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? Int.max
        guard size <= 16 * 1_024 * 1_024 else { throw BotRuntimeError.incompatible("The bot model is too large.") }
        let data = try Data(contentsOf: url)
        let checkpoint = try Data(contentsOf: directory.appendingPathComponent("model.zip"))
        guard sha256(data) == manifest.policySHA256, sha256(checkpoint) == manifest.sourceCheckpointSHA256 else {
            throw BotRuntimeError.incompatible("Bot model verification failed. Export the selected checkpoint again.")
        }
        let document = try JSONDecoder().decode(BotRuntimePolicyDocument.self, from: data)
        guard document.sourceCheckpointSHA256 == manifest.sourceCheckpointSHA256 else {
            throw BotRuntimeError.incompatible("The native policy belongs to a different checkpoint.")
        }
        if let pit = document.pitPolicy {
            let checkpoint = try Data(contentsOf: directory.appendingPathComponent("pit-model.zip"))
            guard sha256(checkpoint) == pit.checkpointSHA256 else {
                throw BotRuntimeError.incompatible("Pit recovery checkpoint verification failed.")
            }
        }
        if let atlas = document.atlasPolicy {
            let weights = try Data(contentsOf: directory.appendingPathComponent("atlas-model.zip"))
            guard sha256(weights) == atlas.checkpointSHA256 else {
                throw BotRuntimeError.incompatible("Atlas direction checkpoint verification failed.")
            }
        }
        return try Self(document: document)
    }

    static func sha256(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    func logits(for input: [Float]) throws -> [Float] {
        let history = BotObservationContract.historyLength
        let width = document.featureNames.count
        guard (input.count == width * history || (width < BotObservationContract.featureCount && input.count == BotObservationContract.featureCount * history)),
              input.allSatisfy({ $0.isFinite && abs($0) <= 4 }) else {
            throw BotRuntimeError.incompatible("Invalid bot observation.")
        }
        // A v1 policy sees its original prefix at each of the four time steps.
        let vector = input.count == width * history ? input : (0..<history).flatMap { step in
            input[(step * BotObservationContract.featureCount)...].prefix(width)
        }
        let features = document.inputColumns.map { columns in columns.map { vector[$0] } } ?? vector
        return try Self.forward(features, layers: document.layers)
    }

    static func forward(_ input: [Float], layers: [BotRuntimeLayer]) throws -> [Float] {
        guard input.count == layers.first?.inputSize, input.allSatisfy(\.isFinite) else {
            throw BotRuntimeError.incompatible("Invalid bot network input.")
        }
        var vector = input
        for layer in layers {
            var result = layer.biases
            layer.weights.withUnsafeBufferPointer { weights in
                vector.withUnsafeBufferPointer { values in
                    result.withUnsafeMutableBufferPointer { output in
                        cblas_sgemv(CblasRowMajor, CblasNoTrans, Int32(layer.outputSize), Int32(layer.inputSize),
                            1, weights.baseAddress!, Int32(layer.inputSize), values.baseAddress!, 1,
                            1, output.baseAddress!, 1)
                    }
                }
            }
            if layer.activation == "tanh" { result = result.map { tanhf($0) } }
            guard result.allSatisfy(\.isFinite) else { throw BotRuntimeError.incompatible("Non-finite bot output.") }
            vector = result
        }
        return vector
    }

    func action(for input: [Float]) throws -> BotAction {
        try Self.action(from: logits(for: input))
    }

    static func action(from logits: [Float]) throws -> BotAction {
        let sizes = logits.count == 10 ? BotObservationContract.actionSizes : BotObservationContract.traverseActionSizes
        guard logits.count == sizes.reduce(0, +), logits.allSatisfy(\.isFinite) else {
            throw BotRuntimeError.incompatible("Invalid bot control scores.")
        }
        var offset = 0
        var values = [Int]()
        for size in sizes {
            var best = 0
            for index in 1..<size where logits[offset + index] > logits[offset + best] { best = index }
            values.append(best)
            offset += size
        }
        return try BotAction(values: values)
    }
}

extension BotNativePolicy {
    /// Frozen native export used in the first-sign replay. Verify the bytes before taking control.
    static let waypointTraverse = Result<BotNativePolicy, Error> {
        let resource = "traverse-batch-202"
        guard let url = Bundle.main.url(forResource: resource, withExtension: "json")
                ?? Bundle.module.url(forResource: resource, withExtension: "json") else {
            throw BotRuntimeError.incompatible("Traverse batch 202 is missing.")
        }
        let data = try Data(contentsOf: url)
        guard sha256(data) == "a1faf409d952c267207cb92b8eba078d79136da0bca1ee3429dc55b776445285" else {
            throw BotRuntimeError.incompatible("Traverse batch 202 failed verification.")
        }
        return try BotNativePolicy(document: JSONDecoder().decode(BotRuntimePolicyDocument.self, from: data))
    }
}

/// Same padding and segmentation as the demonstration exporter. The previous
/// input is the controller's actual last action, never the action being predicted.
struct BotObservationHistory {
    private var history = [[Float]]()
    private var generation: UInt64?
    private var roomID: Int?
    private var timestamp: Double?
    private var cameraSample: (pose: BotBlockadePose, time: Double)?

    mutating func reset() { history = []; generation = nil; roomID = nil; timestamp = nil; cameraSample = nil }

    private mutating func cameraVelocity(_ row: BotObservation, continuous: Bool) -> [Float] {
        let previous = cameraSample
        cameraSample = row.blockadePose.flatMap { $0.valid ? ($0, row.captureTimestamp) : nil }
        guard continuous, let current = cameraSample, let previous,
              current.pose.space == previous.pose.space,
              abs(current.pose.width / previous.pose.width - 1) < 0.01 else { return [0, 0] }
        let dt = current.time - previous.time
        guard dt > 0, dt <= BotObservationContract.maximumCaptureAge else { return [0, 0] }
        let length = current.pose.width * dt
        return [current.pose.x - previous.pose.x, current.pose.y - previous.pose.y].map { Float(min(4, max(-4, $0 / length))) }
    }

    mutating func input(_ observation: BotObservation, previousAction: BotAction, now: Double,
                        schema: Int, maskedKnightDeadline: Double? = nil) -> [Float]? {
        input(observation, previousAction: previousAction, now: now,
              maskedKnightDeadline: maskedKnightDeadline,
              includeScreenTerrain: schema >= BotObservationContract.screenPolicyVersion,
              includeBlockade: schema >= BotObservationContract.blockadePolicyVersion,
              includeGeoCaches: schema >= BotObservationContract.geoPolicyVersion,
              includeAtlas: schema >= BotObservationContract.generalPolicyVersion,
              includeAtlasMap: schema >= BotObservationContract.atlasMapVersion,
              includeRoad: schema >= BotObservationContract.roadVersion,
              includePickup: schema >= BotObservationContract.pickupVersion,
              includeCocoons: schema >= BotObservationContract.cocoonVersion,
              includeDoors: schema >= BotObservationContract.doorVersion,
              includeSharedPath: schema >= BotObservationContract.sharedPathVersion,
              includeCompactGeometry: schema >= BotObservationContract.compactGeometryPolicyVersion,
              compactGeometryVersion: schema)
    }

    mutating func input(_ observation: BotObservation, previousAction: BotAction, now: Double,
                        maskedKnightDeadline: Double? = nil, includeScreenTerrain: Bool = false, includeBlockade: Bool = false,
                        includeGeoCaches: Bool = false, includeAtlas: Bool = false, includeAtlasMap: Bool = false, includeRoad: Bool = false,
                        includePickup: Bool = false, includeCocoons: Bool = false, includeDoors: Bool = false,
                        includeSharedPath: Bool = false, includeCompactGeometry: Bool = false, compactGeometryVersion: Int = 14) -> [Float]? {
        guard observation.isUsable || maskedKnightDeadline.map({ now < $0 }) == true,
              observation.features.count == BotObservationContract.featureCount,
              observation.features.allSatisfy({ $0.isFinite && abs($0) <= 4 }),
              now.isFinite, observation.availableAt.isFinite, observation.capturedAt.isFinite,
              (0...0.25).contains(now - observation.availableAt),
              now < observation.knightPredictionDeadline,
              (0...BotObservationContract.maximumCaptureAge).contains(now - observation.capturedAt)
        else { reset(); return nil }
        let continuous = generation == observation.generation && roomID == observation.roomID
            && timestamp.map { observation.availableAt > $0 && observation.availableAt - $0 <= 0.35 } == true
        if !continuous { history = [] }
        var values = observation.features.map(Float.init)
        values[8] = continuous ? 0 : 1
        values.replaceSubrange(9..<13, with: continuous ? previousAction.previousFeatures : [0, 0, 0, 0])
        if includeBlockade, let obstacle = observation.blockade {
            values.replaceSubrange(13..<16, with: [Float(obstacle.dx), Float(obstacle.dy), Float(obstacle.mark.direction)])
        }
        if includeCompactGeometry {
            values = Array(values[0..<16]) + Array(values[96..<144])
        } else if includeScreenTerrain {
            values += BotTerrainGrid.features(observation.screenTerrain)
        }
        func relativePosition(_ objects: [BotObjectBounds]?) -> [Float] {
            guard let object = observation.nearestObject(in: objects) else { return [0, 0, 0] }
            return [Float(object.x - observation.features[0]), Float(object.y - observation.features[1]), 1]
        }
        if includeGeoCaches { values += relativePosition(observation.geoCaches) }
        if includeAtlas {
            if let view = observation.atlasView, view.left.isFinite, view.right.isFinite {
                let health = view.health.map { Float(min(16, max(0, $0))) / 16 }
                values += [1, Float(min(1, max(0, view.left))), Float(min(1, max(0, view.right))),
                           health == nil ? 0 : 1, health ?? 0]
            } else { values += [0, 0, 0, 0, 0] }
        }
        if includeAtlasMap {
            if let grid = observation.atlasView?.missing, grid.count == 15,
               grid.allSatisfy({ $0.isFinite && (0...1).contains($0) }) {
                values += [1] + grid.map(Float.init)
            } else { values += Array(repeating: 0, count: 16) }
        }
        if includeRoad { values += observation.roadHint?.features ?? [0, 0, 0, 0, 0, 0] }
        if includePickup && !includeCompactGeometry { values += relativePosition(observation.joniBlessings) }
        if includeCocoons { values += relativePosition(observation.lifebloodCocoons) }
        if includeDoors && !includeCompactGeometry { values += BotTerrainGrid.doorFeatures(observation.screenTerrain) }
        if includeSharedPath {
            if observation.hackerPathVersion == 1, let hint = observation.roadHint, hint.dx != 0 || hint.dy != 0 {
                values += [1, Float(hint.dx), Float(hint.dy)]
            } else {
                values += [0, 0, 0]
            }
        }
        if includeCompactGeometry {
            guard values.count == BotObservationContract.compactScalarIndices.count else { reset(); return nil }
            let markings = BotCompactMarkings.features(observation.screenTerrain,
                    knightX: observation.features[0], knightY: observation.features[1], version: compactGeometryVersion)
            values += markings
            if [BotObservationContract.groundContactPolicyVersion, BotObservationContract.landingGeometryPolicyVersion].contains(compactGeometryVersion) {
                values.append(observation.grounded.map { $0 ? 1 : -1 } ?? 0)
            }
            if compactGeometryVersion == BotObservationContract.landingGeometryPolicyVersion {
                let prior = history.last.flatMap { $0.count == values.count + BotLandingGeometry.names.count
                    ? $0.suffix(BotLandingGeometry.names.count) : nil }
                values += BotLandingGeometry.features(markings: markings, height: values[3],
                                                       grounded: observation.grounded, previous: prior)
            }
            if compactGeometryVersion == BotObservationContract.cameraVelocityPolicyVersion {
                values += cameraVelocity(observation, continuous: continuous)
            }
        }
        history.append(values)
        if history.count > BotObservationContract.historyLength { history.removeFirst() }
        generation = observation.generation; roomID = observation.roomID; timestamp = observation.availableAt
        return [Float](repeating: 0, count: (BotObservationContract.historyLength - history.count)
            * values.count) + history.flatMap { $0 }
    }
}

/// Transport ownership survives a perception gap, but a held action does not.
/// Old session tokens can neither renew nor release a newer control session.
struct BotInputLease {
    private(set) var sessionID: UUID?
    private(set) var validUntil: Double = 0
    mutating func begin() -> UUID { let id = UUID(); sessionID = id; validUntil = 0; return id }
    mutating func renew(sessionID id: UUID, until deadline: Double, now: Double) -> Bool {
        guard sessionID == id, now.isFinite, deadline.isFinite, deadline > now, deadline - now <= 0.35 else { return false }
        validUntil = deadline
        return true
    }
    func hasFreshDecision(at now: Double) -> Bool { sessionID != nil && now.isFinite && now < validUntil }
    mutating func neutralize(sessionID id: UUID) { if sessionID == id { validUntil = 0 } }
    mutating func end() { sessionID = nil; validUntil = 0 }
}
