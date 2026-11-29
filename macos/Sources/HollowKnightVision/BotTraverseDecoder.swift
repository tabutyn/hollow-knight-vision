import Foundation

enum TraverseInputFrame: String, Codable {
    case routeRelative, frontierRelative
}

/// The schema-14 Traverse checkpoint learned a predominantly rightward curriculum.
/// Express leftward routes in its rightward frame, then invert its horizontal output.
enum TraverseReflection {
    private static let names = BotObservationContract.compactGeometryNames
    private static func field(_ name: String) -> Int { names.firstIndex(of: name)! }
    private static let knight = field("knight_x"), width = field("knight_width")
    private static let directional = (["previous_horizontal", "blockade_dx", "blockade_direction",
        "geo_cache_dx", "road_dx", "shared_path_dx", "lifeblood_cocoon_dx"]
        + (0..<8).map { "enemy_\($0)_x" }).map(field)
    private static let left = field("atlas_left"), right = field("atlas_right"), grid = field("atlas_missing_0")
    private static let firstMark = field("marking_0_start_dx")

    static func shouldReflect(hint: BotRoadHint?, at t: Double, previousTime: Double?, mirrored: Bool,
                              frame: TraverseInputFrame = .routeRelative) -> Bool {
        guard let hint, hint.dx != 0 || hint.dy != 0, frame == .routeRelative || hint.frontier else { return false }
        let continuous = previousTime.map { t > $0 && t - $0 <= BotObservationContract.maximumCaptureAge } ?? false
        return hint.dx < 0 || (hint.dx == 0 && continuous && mirrored)
    }

    static func input(_ input: [Float], version: Int = BotObservationContract.nearestGeometryPolicyVersion) -> [Float] {
        let hasCamera = version == BotObservationContract.cameraVelocityPolicyVersion
        let widthPerFrame = names.count + (hasCamera ? 2 : 0)
        precondition(input.count == widthPerFrame * BotObservationContract.historyLength)
        var result = input
        for base in stride(from: 0, to: input.count, by: widthPerFrame) {
            if hasCamera { result[base + names.count] = -input[base + names.count] }
            if input[base + width] > 0 { result[base + knight] = 1 - input[base + knight] }
            for i in directional { result[base + i] = -input[base + i] }
            result.swapAt(base + left, base + right)
            for row in 0..<3 {
                let start = base + grid + row * 5
                result.swapAt(start, start + 4)
                result.swapAt(start + 1, start + 3)
            }
            for slot in 0..<BotCompactMarkings.capacity {
                let start = base + firstMark + slot * BotCompactMarkings.fields.count
                // Horizontal markings are always encoded left-to-right. Vertical ones retain low/high Y.
                result[start] = -input[start + 2]
                result[start + 2] = -input[start]
            }
        }
        return result
    }
}

/// Samples the PPO's existing movement distribution only after it stops advancing.
/// Buttons come from the actor. Scene coordinates are used solely to measure displacement.
struct BotTraverseDecoder {
    private var seed: UInt64
    private var anchor: BotNavigationPosition?
    private var direction: (dx: Double, dy: Double)?
    private var anchoredAt = 0.0
    private var previousTime: Double?
    private var trackedRoute: BotRouteTarget?
    private var bestDistance = 0.0
    private var lastRouteProgress = 0.0
    private var lastRouteSeen = -Double.infinity
    private(set) var mirrored = false
    private(set) var sampling = false

    init(seed: UInt64 = .random(in: .min ... .max)) { self.seed = seed }
    mutating func reset() { resetHeading(); trackedRoute = nil }

    private mutating func resetHeading() {
        anchor = nil; direction = nil; previousTime = nil
        mirrored = false; sampling = false
    }

    private mutating func uniform() -> Double {
        seed &+= 0x9e3779b97f4a7c15
        var z = seed
        z = (z ^ (z >> 30)) &* 0xbf58476d1ce4e5b9
        z = (z ^ (z >> 27)) &* 0x94d049bb133111eb
        return Double((z ^ (z >> 31)) >> 11) * 0x1p-53
    }

    mutating func action(policy: BotNativePolicy, input: [Float], row: BotObservation, route: BotRouteTarget? = nil) throws -> BotAction {
        let version = policy.document.observationSchemaVersion
        guard [BotObservationContract.nearestGeometryPolicyVersion, BotObservationContract.cameraVelocityPolicyVersion].contains(version),
              policy.document.actionSizes == BotObservationContract.traverseActionSizes else {
            reset()
            return try policy.action(for: input)
        }
        guard let hint = row.roadHint, hint.dx != 0 || hint.dy != 0 else {
            // The Atlas can briefly lose the projected hop during a jump.
            resetHeading()
            return try policy.action(for: input)
        }
        guard let names = BotObservationContract.policyNames(for: version), input.count == names.count * BotObservationContract.historyLength else {
            throw BotRuntimeError.incompatible("Incomplete Traverse observation history.")
        }
        let t = row.capturedAt
        let continuous = previousTime.map { t > $0 && t - $0 <= BotObservationContract.maximumCaptureAge } ?? false
        let reflect = TraverseReflection.shouldReflect(hint: hint, at: t, previousTime: previousTime, mirrored: mirrored,
                                                       frame: policy.document.traverseInputFrame ?? .routeRelative)
        let norm = hypot(hint.dx, hint.dy)
        let forward = (dx: hint.dx / norm, dy: hint.dy / norm)
        // Measure advance along the local waypoint. Bouncing vertically at a wall
        // or walking away from a landing should not restart the stall clock.
        if !continuous || mirrored != reflect || direction.map({ $0.dx * forward.dx + $0.dy * forward.dy < 0.5 }) == true {
            anchor = nil
        }
        previousTime = t
        mirrored = reflect
        let position = row.policyScene?.navigationPosition
        if let position, let origin = anchor, origin.chart == position.chart, let direction,
           Double(position.feet.x - origin.feet.x) * direction.dx +
           Double(position.feet.y - origin.feet.y) * direction.dy <= Double(max(3, position.arrivalRadius)) {
            sampling = t - anchoredAt >= 0.7
        } else {
            anchor = position
            direction = forward
            anchoredAt = t
            sampling = false
        }
        var stallTime = sampling ? t - anchoredAt : 0
        // A Knight can keep moving between two ledges while making no net
        // progress towards the same Atlas destination. The route distance is
        // clipped at 1, so only use it when actual changes are observable.
        if let route, route.hint == hint, hint.distance < 1 {
            if !(0...BotObservationContract.maximumCaptureAge).contains(t - lastRouteSeen) ||
                trackedRoute?.matches(route) != true || hint.distance < bestDistance - 0.005 {
                bestDistance = hint.distance
                lastRouteProgress = t
            }
            trackedRoute = route
            lastRouteSeen = t
            if t - lastRouteProgress >= 6 {
                stallTime = max(stallTime, t - lastRouteProgress - 6 + 0.7)
                sampling = true
            }
        } else { trackedRoute = nil }
        let logits = try policy.logits(for: reflect ? TraverseReflection.input(input, version: version) : input)
        var values = try BotNativePolicy.action(from: logits).values
        if sampling {
            let warmup = min(1, max(0, (stallTime - 1.5) / 2))
            var offset = 0
            // The five new ability heads retain greedy decoding (the expanded checkpoint only learned the first four).
            for (head, size) in BotObservationContract.actionSizes.enumerated() {
                let scores = logits[offset..<(offset + size)]
                let maxScore = scores.max()!
                // An out-of-distribution contact can split logits by several dozen.
                // After a prolonged stall keep the odds within 12:1 per head so
                // even a saturated actor can release its current buttons.
                let recoveryTemperature = max(2, Double(maxScore - scores.min()!) / log(12.0))
                let temperature = 1 + warmup * (recoveryTemperature - 1)
                let weights = scores.map { exp(Double($0 - maxScore) / temperature) }
                var draw = uniform() * weights.reduce(0, +)
                values[head] = size - 1
                for i in weights.indices {
                    draw -= weights[i]
                    if draw < 0 { values[head] = i; break }
                }
                offset += size
            }
        }
        if reflect && values[0] != 0 { values[0] = 3 - values[0] }
        return try BotAction(values: values)
    }
}
