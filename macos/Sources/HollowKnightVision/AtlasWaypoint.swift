import Combine
import Foundation

struct AtlasWaypoint: Codable, Equatable, Identifiable {
    let id: UUID
    let scene: String
    let number: Int
    /// The Knight's grounded feet in game world units.
    var world: CGPoint
    var name: String { "Waypoint \(number)" }
}

final class AtlasWaypointStore: ObservableObject {
    @Published private(set) var points = [AtlasWaypoint]()
    @Published private(set) var issue: String?
    private let file: URL
    private var readable = true

    init(file: URL = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("HollowKnightVision/atlas-waypoints-v1.json")) {
        self.file = file
        do { points = try JSONDecoder().decode([AtlasWaypoint].self, from: Data(contentsOf: file)) }
        catch let error as CocoaError where error.code == .fileReadNoSuchFile {}
        catch { issue = error.localizedDescription; readable = false }
    }

    @discardableResult
    func add(scene: String, world: CGPoint) -> AtlasWaypoint? {
        guard !scene.isEmpty, world.x.isFinite, world.y.isFinite else { return nil }
        let number = points.filter { $0.scene == scene }.map(\.number).max() ?? 0
        let point = AtlasWaypoint(id: UUID(), scene: scene, number: number + 1, world: world)
        return save(points + [point]) ? point : nil
    }

    func move(_ point: AtlasWaypoint, to world: CGPoint) -> AtlasWaypoint? {
        guard let index = points.firstIndex(where: { $0.id == point.id }), world.x.isFinite, world.y.isFinite else { return nil }
        var updated = points
        updated[index].world = world
        return save(updated) ? updated[index] : nil
    }

    func remove(_ point: AtlasWaypoint) -> Bool { save(points.filter { $0.id != point.id }) }

    private func save(_ updated: [AtlasWaypoint]) -> Bool {
        guard readable else { return false }
        do {
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder().encode(updated).write(to: file, options: .atomic)
            points = updated
            issue = nil
            return true
        } catch { issue = error.localizedDescription; return false }
    }
}

extension AtlasPathMap {
    /// Accept a click on either the actual floor or its raised walk line.
    func waypointGround(at atlas: CGPoint, tolerance: CGFloat, placements: [(String, CGPoint)]) -> (scene: String, world: CGPoint)? {
        guard tolerance.isFinite, tolerance >= 0 else { return nil }
        var best = CGFloat.infinity
        var hit: (String, CGPoint)?
        for (key, offset) in placements {
            guard let calibration = calibration(room: key), calibration.valid, let graph = graph(room: key) else { continue }
            let local = CGPoint(x: atlas.x - offset.x, y: atlas.y - offset.y)
            guard PathPoint.supports(local) else { continue }
            for floor in graph.floors {
                let x = min(CGFloat(floor.right), max(CGFloat(floor.left), local.x))
                let y = CGFloat(floor.y)
                let dy = min(abs(local.y - y), abs(local.y - y - CGFloat(graph.knightHeight)))
                let distance = hypot(local.x - x, dy)
                guard distance <= tolerance, distance < best else { continue }
                best = distance
                hit = (calibration.scene, CGPoint(x: (x - calibration.origin.x) / calibration.scale.x,
                                                  y: (y - calibration.origin.y) / calibration.scale.y))
            }
        }
        return hit
    }
}
