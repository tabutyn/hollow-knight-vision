import CoreGraphics
import Foundation
import XCTest
@testable import HollowKnightVision

final class ObjectModelProbeTests: XCTestCase {
    func testNativeInferenceWithAndWithoutAnImageHonorsTrainedClasses() throws {
        let run = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: run) }
        try FileManager.default.createDirectory(at: run, withIntermediateDirectories: true)
        let model = try XCTUnwrap(Bundle.module.url(forResource: "probe-detector", withExtension: "mlpackage")
            ?? Bundle(for: Self.self).url(forResource: "probe-detector", withExtension: "mlmodelc"))
        try FileManager.default.copyItem(at: model, to: run.appendingPathComponent(model.lastPathComponent))
        // Two synthetic heatmaps score 0.75 and 0.9 on black. The second head has no training evidence.
        let manifest = #"{"modelFilename":"\#(model.lastPathComponent)","classIdentifiers":["game.playable-knight","enemies.crawlid"],"trainedClassIdentifiers":["game.playable-knight"]}"#
        try Data(manifest.utf8).write(to: run.appendingPathComponent("training.json"))
        let blank = try ObjectModelProbe.run([run.path])
        XCTAssertTrue(blank.ok)
        XCTAssertTrue(blank.inferenceRan)
        XCTAssertEqual(blank.detections.map(\.classIdentifier), ["game.playable-knight"])
        XCTAssertEqual(try XCTUnwrap(blank.detections.first).confidence, 0.75, accuracy: 0.002)
        let image = run.appendingPathComponent("bright frame.png")
        let context = try XCTUnwrap(CGContext(data: nil, width: 640, height: 360, bitsPerComponent: 8,
            bytesPerRow: 640 * 4, space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue))
        context.setFillColor(CGColor(gray: 0.1, alpha: 1))
        context.fill(CGRect(x: 0, y: 0, width: 640, height: 360))
        XCTAssertTrue(ImageFileIO.writePNG(try XCTUnwrap(context.makeImage()), to: image))
        let actual = try ObjectModelProbe.run([run.path, "--cpu-only", "--image", image.path])
        XCTAssertEqual(actual.trainedClassIdentifiers, ["game.playable-knight"])
        let box = try XCTUnwrap(actual.detections.first)
        XCTAssertGreaterThan(box.confidence, 0.75)
        XCTAssertEqual(box.box.x, 0.25, accuracy: 0.001)
        XCTAssertEqual(box.box.y, 0.30, accuracy: 0.001)
        XCTAssertThrowsError(try ObjectModelProbe.run([run.path, "--image", image.path + ".missing"]))
        let library = run.appendingPathComponent("separate library")
        let version = library.appendingPathComponent("models-v1/shared-object-model/v8.0")
        try FileManager.default.createDirectory(at: version, withIntermediateDirectories: true)
        try FileManager.default.copyItem(at: model, to: version.appendingPathComponent(model.lastPathComponent))
        let id = UUID(), point = LabelingModelRestorePoint(classIdentifier: "shared-object-model",
            version: .init(major: 8, minor: 0), sourceRunIdentifier: id, createdAt: Date(), modelFilename: model.lastPathComponent)
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(point).write(to: version.appendingPathComponent(LabelingModelVersionStore.restoreManifestFilename))
        let disabled = try ObjectModelProbe.run([version.path])
        XCTAssertFalse(disabled.inferenceRan)
        XCTAssertTrue(disabled.detections.isEmpty)
        let source = library.appendingPathComponent("training-v1/runs/" + id.uuidString.lowercased())
        try FileManager.default.createDirectory(at: source, withIntermediateDirectories: true)
        let evidence = #"{"datasetIdentifier":"\#(UUID().uuidString)","trainedClassIdentifiers":["game.playable-knight"]}"#
        try Data(evidence.utf8).write(to: source.appendingPathComponent("training.json"))
        let restored = try ObjectModelProbe.run([version.path])
        XCTAssertTrue(restored.inferenceRan)
        XCTAssertEqual(restored.detections.map(\.classIdentifier), ["game.playable-knight"])

    }

    func testMissingModelAndInvalidArgumentsFailWithoutStartingTheApp() throws {
        let run = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: run) }
        try FileManager.default.createDirectory(at: run, withIntermediateDirectories: true)
        for manifest in [#"{"modelFilename":"Detector.onnx"}"#, #"{"modelFilename":"../Other.mlpackage"}"#,
                         #"{"modelFilename":"Detector.mlpackage","classIdentifiers":["enemies.crawlid"]}"#] {
            try Data(manifest.utf8).write(to: run.appendingPathComponent("training.json"))
            XCTAssertThrowsError(try ObjectModelProbe.run([run.path])) { XCTAssertTrue($0 is ObjectModelProbe.Failure) }
        }
        for arguments in [[], ["--cpu-only"], [run.path, "--image"], [run.path, "--other"],
                          [run.path, "--cpu-only", "--cpu-only"]] {
            XCTAssertThrowsError(try ObjectModelProbe.Arguments(arguments))
        }
    }
}
