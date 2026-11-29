import CoreGraphics
import CoreML
import Foundation

enum ObjectModelProbe {
    struct Failure: LocalizedError {
        let message: String
        init(_ message: String) { self.message = message }
        var errorDescription: String? { message }
    }

    private struct Manifest: Decodable {
        let modelFilename: String
        let classIdentifiers: [String]?
        let trainedClassIdentifiers: [String]?
        let classIdentifier: String?
        let id: TrainingRunIdentifier?
        let datasetIdentifier: UUID?
    }

    struct Report: Encodable {
        let ok = true
        let mode = "model-probe"
        let model: String
        let classIdentifiers: [String]
        let trainedClassIdentifiers: [String]
        let inferenceRan: Bool
        let elapsedMilliseconds: Double
        let detections: [Detection]
    }

    struct Detection: Encodable {
        struct Box: Encodable { let x, y, width, height: Double }
        let classIdentifier: String
        let box: Box
        let confidence: Double
        let sourceFrameIdentifier: UInt64
    }

    struct Arguments {
        let runDirectory: URL
        var image: URL?
        var cpuOnly = false

        init(_ arguments: [String]) throws {
            let usage = "Expected --model-probe RUN_DIR [--image PNG] [--cpu-only]."
            var options = arguments.makeIterator()
            guard let path = options.next(), !path.isEmpty, !path.hasPrefix("--") else {
                throw Failure(usage)
            }
            runDirectory = URL(fileURLWithPath: path, isDirectory: true)
            while let option = options.next() {
                switch option {
                case "--cpu-only" where !cpuOnly:
                    cpuOnly = true
                case "--image" where image == nil:
                    guard let path = options.next(), !path.isEmpty, !path.hasPrefix("--") else {
                        throw Failure(usage)
                    }
                    image = URL(fileURLWithPath: path)
                default:
                    throw Failure(usage)
                }
            }
        }
    }

    private static func source(in run: URL) throws -> (artifact: LabelingActiveModelArtifact, classes: [String]) {
        let receipt = run.appendingPathComponent(LabelingModelVersionStore.restoreManifestFilename)
        if FileManager.default.fileExists(atPath: receipt.path) {
            let decoder = JSONDecoder()
            decoder.dateDecodingStrategy = .iso8601
            let point = try decoder.decode(LabelingModelRestorePoint.self, from: Data(contentsOf: receipt))
            let library = run.deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            let trained = point.trainedClassIdentifiers.map { Set($0.map(LabelingClassIdentity.canonicalIdentifier)) }
                ?? LabelingTrainingEvidence.trainedClasses(runIdentifier: point.sourceRunIdentifier,
                    trainingRootURL: library.appendingPathComponent("training-v1"))
            let artifact = LabelingActiveModelArtifact(classIdentifier: point.classIdentifier,
                version: point.version, modelURL: try modelURL(point.modelFilename, in: run),
                trainedClassIdentifiers: trained, sourceRunIdentifier: point.sourceRunIdentifier)
            return (artifact, trained.sorted())
        }
        let summary = try JSONDecoder().decode(Manifest.self,
            from: Data(contentsOf: run.appendingPathComponent("training.json")))
        let model = try modelURL(summary.modelFilename, in: run)
        let trained = summary.trainedClassIdentifiers.map {
            Set($0.map(LabelingClassIdentity.canonicalIdentifier))
        } ?? summary.datasetIdentifier.map { id in
            let datasets = run.deletingLastPathComponent().deletingLastPathComponent()
                .appendingPathComponent("datasets", isDirectory: true)
            return LabelingTrainingEvidence.positiveClasses(in: datasets.appendingPathComponent(id.uuidString.lowercased()))
        } ?? []
        let artifact = LabelingActiveModelArtifact(classIdentifier: summary.classIdentifier ?? LabelingModelIdentity.sharedObjectModel,
            version: .init(major: 0, minor: 0), modelURL: model, trainedClassIdentifiers: trained,
            sourceRunIdentifier: summary.id?.wrappedValue)
        return (artifact, summary.classIdentifiers ?? trained.sorted())
    }

    private static func modelURL(_ filename: String, in directory: URL) throws -> URL {
        let model = directory.appendingPathComponent(filename)
        guard model.lastPathComponent == filename,
              ["mlpackage", "mlmodelc", "mlmodel"].contains(model.pathExtension) else {
            throw Failure("The selected model needs a native Core ML export.")
        }
        guard FileManager.default.fileExists(atPath: model.path) else {
            throw Failure("The selected model is missing at \(model.path).")
        }
        return model
    }

    static func run(_ arguments: [String]) throws -> Report {
        let options = try Arguments(arguments)
        let (artifact, classes) = try source(in: options.runDirectory)
        let image: CGImage
        if let url = options.image {
            guard let loaded = ImageFileIO.load(url) else {
                throw Failure("Could not read the probe image at \(url.path).")
            }
            image = loaded
        } else {
            guard let context = CGContext(data: nil, width: 640, height: 360, bitsPerComponent: 8,
                bytesPerRow: 640 * 4, space: CGColorSpaceCreateDeviceRGB(),
                bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else {
                throw Failure("Could not create a blank probe frame.")
            }
            context.setFillColor(gray: 0, alpha: 1)
            context.fill(CGRect(x: 0, y: 0, width: 640, height: 360))
            guard let black = context.makeImage() else { throw Failure("Could not read the blank probe frame.") }
            image = black
        }

        let trained = artifact.trainedClassIdentifiers.sorted()
        guard !trained.isEmpty else {
            return Report(model: artifact.modelURL.path, classIdentifiers: classes, trainedClassIdentifiers: [],
                inferenceRan: false, elapsedMilliseconds: 0, detections: [])
        }
        let compiled = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: compiled) }
        let detector = LiveObjectDetector()
        try detector.load([artifact], compiledDirectory: compiled, computeUnits: options.cpuOnly ? .cpuOnly : .all)
        let start = ProcessInfo.processInfo.systemUptime
        let results = try detector.detect(in: image, sourceFrameIdentifier: 1)
        let duration = ProcessInfo.processInfo.systemUptime - start
        return Report(model: artifact.modelURL.path, classIdentifiers: classes,
            trainedClassIdentifiers: trained, inferenceRan: true, elapsedMilliseconds: duration * 1_000,
            detections: results.map {
                Detection(classIdentifier: $0.classIdentifier,
                    box: .init(x: $0.normalizedRect.minX, y: $0.normalizedRect.minY,
                               width: $0.normalizedRect.width, height: $0.normalizedRect.height),
                    confidence: $0.confidence, sourceFrameIdentifier: $0.sourceFrameIdentifier)
            })
    }
}
