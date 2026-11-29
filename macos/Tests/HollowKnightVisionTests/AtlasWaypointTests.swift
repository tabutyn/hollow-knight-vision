import XCTest
@testable import HollowKnightVision

final class AtlasWaypointTests: XCTestCase {
    private let chart = "test-atlas-room"
    private let scene = "Tutorial_01"
    private let scale = CGPoint(x: 10, y: 10)

    private func map() -> AtlasPathMap {
        let paths = AtlasPathMap(store: .init(file: FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)))
        let floor = GroundTruthWorldLine(sceneName: scene, minimumWorldX: 0, maximumWorldX: 48.5,
            worldY: 11.4, kind: .positive, seededFromDetector: false)
        paths.setAuthored(room: chart, calibration: .init(scene: scene, origin: .zero, scale: scale), document: .init(lines: [floor]))
        return paths
    }

    private func capture(at time: Double? = nil) throws -> BotObservation {
        // First approach frame from the frozen batch 202 King's Pass sign replay.
        let url = try XCTUnwrap(Bundle.module.url(forResource: "waypoint-approach", withExtension: "json"))
        let original = try Data(contentsOf: url)
        var fields = try XCTUnwrap(JSONSerialization.jsonObject(with: original) as? [String: Any])
        if let time {
            for key in ["captureTimestamp", "capturedAt", "availableAt"] { fields[key] = time }
        }
        var row = try JSONDecoder().decode(BotObservation.self, from: JSONSerialization.data(withJSONObject: fields))
        row.policyScene = .init(room: row.roomID, grounded: true, recovery: nil, enemies: [], cocoons: [])
        return row
    }

    private func target(_ x: Int) -> AtlasWaypoint {
        .init(id: UUID(), scene: scene, number: x, world: .init(x: CGFloat(x), y: 11.4))
    }

    func testPlacementOnGroundAndRaisedWalkLinePersistsAcrossReprojectionAndRemoval() throws {
        let paths = map()
        let offset = CGPoint(x: -100, y: 20)
        let room = [(chart, offset)]
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: file) }
        let store = AtlasWaypointStore(file: file)
        for (i, x) in [5, 15, 25, 35].enumerated() {
            let y = i.isMultiple(of: 2) ? 134 : 147
            let hit = try XCTUnwrap(paths.waypointGround(at: .init(x: x * 10 - 100, y: y), tolerance: 2, placements: room))
            let point = try XCTUnwrap(store.add(scene: hit.scene, world: hit.world))
            XCTAssertEqual(point.world, .init(x: CGFloat(x), y: 11.4))
            XCTAssertEqual(point.number, i + 1)
        }
        XCTAssertNil(paths.waypointGround(at: .init(x: 50, y: 300), tolerance: 3, placements: room))
        let reopened = AtlasWaypointStore(file: file)
        XCTAssertEqual(reopened.points, store.points)
        let moved = try XCTUnwrap(reopened.move(reopened.points[2], to: .init(x: 28, y: 11.4)))
        XCTAssertEqual(moved.id, store.points[2].id)
        XCTAssertEqual(AtlasWaypointStore(file: file).points[2].world.x, 28)
        let ids = reopened.points.map(\.id)
        XCTAssertTrue(reopened.remove(reopened.points[1]))
        XCTAssertEqual(AtlasWaypointStore(file: file).points.map(\.id), [ids[0], ids[2], ids[3]])
        let otherAtlas = AtlasPathCalibration(scene: scene, origin: .init(x: 100, y: -50), scale: .init(x: 20, y: 20))
        XCTAssertEqual(otherAtlas.local(reopened.points[0].world), .init(x: 200, y: 178))
    }

    func testFourFloorPointsGiveTwelveDirectedRoutes() throws {
        let paths = map()
        let points = [5, 15, 25, 35].map(target)
        let recorded = try capture()
        for from in points {
            for to in points where from.id != to.id {
                var row = recorded
                row.features[0] = from.world.x * 10 / 640
                paths.observe(room: chart, camera: .zero, width: 640, row: &row, grounded: true, waypoint: to)
                let route = try XCTUnwrap(row.policyScene?.routes.first)
                XCTAssertEqual(row.policyScene?.manualWaypoint?.point.id, to.id)
                XCTAssertEqual(route.goal.x, Int(to.world.x * 10))
                XCTAssertEqual(route.hint.dx, from.world.x < to.world.x ? 1 : -1)
                XCTAssertFalse(route.hint.frontier)
            }
        }
    }

    func testRaisedLandingKeepsItsFinalGoalAcrossHopsAndDisconnectedFloorHasNoRoute() throws {
        let paths = map()
        let platforms = [(0.0, 30.0, 11.4), (32.0, 42.0, 13.4), (80.0, 90.0, 60.0)]
        let floors = platforms.map { left, right, height in
            GroundTruthWorldLine(sceneName: scene, minimumWorldX: left, maximumWorldX: right,
                                 worldY: height, kind: .positive, seededFromDetector: false)
        }
        paths.setAuthored(room: chart, calibration: .init(scene: scene, origin: .zero, scale: scale), document: .init(lines: floors))
        var row = try capture()
        let landing = AtlasWaypoint(id: UUID(), scene: scene, number: 1, world: .init(x: 40, y: 13.4))
        for x in [50.0, 290.0] {
            row.features[0] = x / 640
            paths.observe(room: chart, camera: .zero, width: 640, row: &row, grounded: true, waypoint: landing)
            let route = try XCTUnwrap(row.policyScene?.routes.first)
            XCTAssertNotEqual(route.waypoint, route.goal)
            XCTAssertEqual(route.goal.x, 400)
            XCTAssertEqual(row.policyScene?.manualWaypoint?.ground, PathPoint(400, 134))
        }
        let island = AtlasWaypoint(id: UUID(), scene: scene, number: 2, world: .init(x: 85, y: 60))
        paths.observe(room: chart, camera: .zero, width: 640, row: &row, grounded: true, waypoint: island)
        XCTAssertEqual(row.policyScene?.manualWaypoint?.hasFloor, true)
        XCTAssertEqual(row.policyScene?.routes, [])
        XCTAssertNil(row.roadHint)
    }

    func testRetargetUsesFrozenActorAndStopsOnlyOnMeasuredGroundedArrival() throws {
        let paths = map()
        let recorded = try capture()
        let actor = try BotNativePolicy.waypointTraverse.get()
        XCTAssertEqual(actor.document.sourceCheckpointSHA256, "4538f75904eea585ebbc173938536eb2f6e61054adca88d18e3d32734bcdf2ea")
        var time = recorded.availableAt
        let player = BotPlaybackController(loadModel: false, now: { time }, hasFocus: { true })
        var controls = [BotAction](), ended = [UUID](), leases = [UUID]()
        player.configure(canContinue: { true }, begin: { let id = UUID(); leases.append(id); return id },
            apply: { action, _, _ in controls.append(action); return true }, neutralize: { _ in }, end: { ended.append($0) })
        defer { player.stop() }
        func frame(_ goal: AtlasWaypoint?, x: Double? = nil, grounded: Bool = true,
                   chart key: String? = nil) throws -> BotObservation {
            time += 0.05
            var row = try capture(at: time)
            if let x { row.features[0] = x / 640 }
            row.policyScene = .init(room: row.roomID, grounded: grounded, recovery: nil, enemies: [], cocoons: [])
            paths.observe(room: chart, camera: .zero, width: 640, row: &row, grounded: grounded, waypoint: goal)
            if let key, let p = row.policyScene?.navigationPosition {
                row.policyScene?.navigationPosition = .init(chart: key, feet: p.feet, arrivalRadius: p.arrivalRadius)
            }
            player.observe(row)
            let drained = expectation(description: "controller received frame")
            DispatchQueue.main.async { drained.fulfill() }
            wait(for: [drained], timeout: 2)
            return row
        }
        _ = try frame(nil)
        let left = target(5), right = target(42)
        for (point, old) in [(left, right), (right, left)] {
            XCTAssertTrue(player.seek(point, in: chart))
            XCTAssertEqual(player.modelName, "batch-00202")
            let before = controls.count
            _ = try frame(old)
            XCTAssertEqual(controls.count, before, "A buffered frame for the previous destination must release controls")
            let row = try frame(point)
            XCTAssertEqual(controls.count, before + 1)
            var history = BotObservationHistory()
            let input = try XCTUnwrap(history.input(row, previousAction: .neutral, now: time, schema: 17))
            XCTAssertEqual(input.count, 828)
            let expected = try actor.action(for: input)
            XCTAssertEqual(controls.last, expected)
            XCTAssertEqual(expected.buttons, point.id == left.id ? [.left] : [.right])
            print("Batch 202, recorded King's Pass frame, goal \(point.world.x), route dx \(row.roadHint?.dx ?? 0), actor \(expected.displayName)")
        }
        XCTAssertEqual(ended, [leases[0]])
        XCTAssertFalse(player.automaticPoliciesEnabled)
        var moved = right
        moved.world.x = 40
        XCTAssertTrue(player.seek(moved, in: chart))
        let beforeMove = controls.count
        _ = try frame(right, x: 420)
        XCTAssertTrue(player.isActive)
        XCTAssertEqual(controls.count, beforeMove)
        _ = try frame(moved, x: 400, grounded: false)
        XCTAssertTrue(player.isActive)
        _ = try frame(moved, x: 400)
        XCTAssertEqual(player.status, "Reached " + moved.name)
        XCTAssertEqual(ended, leases)
        XCTAssertFalse(player.isActive)
        let unreachable = target(1000)
        XCTAssertTrue(player.seek(unreachable, in: chart))
        let count = controls.count
        _ = try frame(unreachable)
        XCTAssertEqual(controls.count, count)
        XCTAssertTrue(player.isWaiting)
        _ = try frame(unreachable, chart: "another-room")
        XCTAssertFalse(player.isActive)
        XCTAssertEqual(ended, leases)
    }
}
