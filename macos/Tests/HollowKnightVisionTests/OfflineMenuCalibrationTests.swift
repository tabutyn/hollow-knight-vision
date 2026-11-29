import CoreGraphics
import Foundation
import XCTest
@testable import HollowKnightVision

final class OfflineMenuCalibrationTests: XCTestCase {
    func testExplicitLibraryUsesItsOwnEnglishCapturesAndFallsBackToItsAnnotations() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let examples = root.appendingPathComponent("labeling-v1/examples", isDirectory: true)
        let store = LabelingExampleStore(rootURL: examples)
        let (image, rectangles) = try optionsFixture()
        let example = try store.saveDraft(image: image, context: .options, rectangles: rectangles)
        let captures = MenuStencilLiveCaptureStore(rootURL: root.appendingPathComponent("menu-stencil-live-v1/captures"))
        let output = root.appendingPathComponent("review.json")
        func measuredGameState() throws -> MenuStencilCalibration.State {
            let report = try MenuStencilCalibrationGenerator.run(examplesRootURL: examples, outputURL: output)
            XCTAssertEqual(report.measuredStateCount, 1)
            return try XCTUnwrap(MenuStencilCalibration.load(output)?.scene(.options)?.states.first {
                $0.selectedIdentifier == "options.game" && $0.measured
            })
        }
        _ = try captures.save(image: image, contextIdentifier: "options", selectedIdentifier: "options.game",
                              selectedName: "Game", languageIdentifier: "fr")
        XCTAssertEqual(try measuredGameState().sourceExampleIdentifier, example.id)
        let english = try captures.save(image: image, contextIdentifier: "options", selectedIdentifier: "options.game",
                                        selectedName: "Game", languageIdentifier: "en")
        XCTAssertNil(try measuredGameState().sourceExampleIdentifier)
        try Data([0]).write(to: english.imageURL)
        XCTAssertEqual(try measuredGameState().sourceExampleIdentifier, example.id)
    }

    func testCommandResolvesBothPathFormsAndRejectsInvalidPathsBeforeWriting() throws {
        let examplesFlag = "--menu-stencil-examples", outputFlag = "--menu-stencil-calibration-output"
        let examples = "/tmp/one library/labeling-v1/examples", output = "/tmp/a=b.json"
        for args in [[examplesFlag, examples, outputFlag + "=" + output],
                     [outputFlag, output, examplesFlag + "=" + examples]] {
            let parsed = try MenuStencilCalibrationArguments(["--calibrate-menu-stencils"] + args)
            XCTAssertEqual(parsed.examples.path, examples)
            XCTAssertEqual(parsed.output.path, output)
        }
        let defaults = try MenuStencilCalibrationArguments([])
        XCTAssertEqual(defaults.examples, LabelingExampleStore.defaultRootURL())
        XCTAssertEqual(MenuStencilLiveCaptureStore.rootURL(forExamples: defaults.examples),
                       MenuStencilLiveCaptureStore.defaultRootURL())
        XCTAssertEqual(try MenuStencilCalibrationArguments([examplesFlag, examples]).output.path,
                       "/tmp/one library/labeling-v1/menu-stencil-positions.json")
        for args in [[examplesFlag], [examplesFlag + "="], [examplesFlag, outputFlag], [""], ["--unknown", "x"],
                     [outputFlag, "a", outputFlag + "=b"]] {
            XCTAssertThrowsError(try MenuStencilCalibrationArguments(args))
        }
    }

    private func optionsFixture() throws -> (CGImage, [LabelingDraftRectangle]) {
        let width = 160, height = 144
        var pixels = [UInt8](repeating: 0, count: width * height * 4)
        var rectangles = [LabelingDraftRectangle]()
        func paint(_ id: String, x: Int, y: Int, width w: Int, pattern: Int) {
            let rect = CGRect(x: Double(x) / Double(width), y: Double(y) / Double(height),
                              width: Double(w) / Double(width), height: 7.0 / Double(height))
            rectangles.append(.init(id: UUID(), classID: id, normalizedRect: rect))
            for dy in 0..<7 {
                for dx in 0..<w {
                    let offset = ((y + dy) * width + x + dx) * 4
                    let value = UInt8(140 + (dx * 11 + dy * 19 + pattern * 23) % 110)
                    for channel in 0..<3 { pixels[offset + channel] = value }
                }
            }
        }
        let selector = LabelingClassIdentity.selectDecoration
        var selectedY = 0
        for (row, label) in LabelingContext.options.labels.filter({ $0.id != selector }).enumerated() {
            let y = 7 + row * 16
            paint(label.id, x: 64, y: y, width: 32, pattern: row)
            if label.id == "options.game" { selectedY = y }
        }
        paint(selector, x: 49, y: selectedY, width: 8, pattern: 12)
        paint(selector, x: 103, y: selectedY, width: 8, pattern: 18)
        let provider = try XCTUnwrap(CGDataProvider(data: Data(pixels) as CFData))
        let image = try XCTUnwrap(CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32,
            bytesPerRow: width * 4, space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.noneSkipLast.rawValue), provider: provider,
            decode: nil, shouldInterpolate: false, intent: .defaultIntent))
        return (image, rectangles)
    }
}
