import XCTest
@testable import HollowKnightVision

@MainActor
final class NotebookReviewTests: XCTestCase {
    private let resident = ThinkingInventory.Resident(model: .gemma, server: ThinkingClient.primary, contextLength: 4096)

    private func reply(_ json: String) throws -> Data {
        try JSONSerialization.data(withJSONObject: ["message": ["role": "assistant", "content": json]])
    }

    private func see(_ text: String, in reader: GameTextReader) async throws {
        let bitmap = CGContext(data: nil, width: 2, height: 2, bitsPerComponent: 8, bytesPerRow: 8,
            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
        let image = try XCTUnwrap(bitmap?.makeImage())
        let line = GameTextLine(id: 1, text: text, bounds: .zero, confidence: 1)
        let frame = GameTextScan(image: image, language: "en", context: "Game capture", lines: [line],
                                 capturedAt: ProcessInfo.processInfo.systemUptime, milliseconds: 0)
        try await reader.store(frame, previous: [line])
    }

    func testResidentReviewAndCitedNotesFollowTheSaveWhileRawTranscriptAndPolicyUseOCR() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let reader = GameTextReader(directory: directory)
        let profile = SaveProfileAtlas(slot: 1)
        reader.selectProfile(profile)
        try reader.setPlaythroughGoal("Find the West Gate")
        try await see("Buy a map for 55 Geo", in: reader)
        try await see("The West Gate is past the lfit.", in: reader)
        let transcript = reader.transcript
        var batch = GameTextReader.ReviewBatch()
        await reader.monitorReview(enabled: false) { XCTFail("Disabled review consulted a model"); return nil }
        let waiting = try await reader.reviewBatch(&batch) { nil }
        XCTAssertEqual(waiting, 12)
        XCTAssertTrue(reader.reviewStatus?.contains("loaded") == true)

        let inspector = ThinkingInspector()
        var client = NotebookReviewClient(resident: resident, record: inspector.record)
        client.post = { url, body in
            XCTAssertEqual(url, self.resident.server.appendingPathComponent("chat"))
            XCTAssertEqual(body["model"] as? String, self.resident.model.rawValue)
            XCTAssertEqual((body["options"] as? [String: Int])?["num_ctx"], 4096)
            let kind = try XCTUnwrap(inspector.latestMessageKind)
            let sent = try XCTUnwrap(inspector.sentMessages[kind])
            let messages = try XCTUnwrap(body["messages"] as? [[String: String]])
            XCTAssertEqual(messages, [["role": "system", "content": sent.system], ["role": "user", "content": sent.user]])
            let actualFormat = try XCTUnwrap(body["format"] as? NSDictionary)
            let copied = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(sent.schema.utf8)) as? NSDictionary)
            XCTAssertEqual(actualFormat, copied)
            if kind == .transcription {
                XCTAssertTrue(sent.user.contains("lfit"))
                return try self.reply(#"{"readings":[{"id":0,"text":"Buy a map for 35 Geo","label":"shop"},{"id":1,"text":"The West Gate is past the lift.","label":"sign"}]}"#)
            }
            XCTAssertEqual(kind, .questNotes)
            XCTAssertTrue(sent.user.contains("[R2 · Game capture] The West Gate is past the lift."))
            return try self.reply(#"{"quests":[],"destinations":[{"text":"The West Gate","sources":[2]}],"unknowns":[]}"#)
        }
        _ = try await reader.reviewBatch(&batch) { client }
        XCTAssertEqual(reader.memory.map(\.reviewedText), ["Buy a map for 55 Geo", "The West Gate is past the lift."])
        XCTAssertEqual(reader.transcript, transcript)
        XCTAssertTrue(reader.questEvidence.contains(#""sources":[2]"#))
        let policy = try await reader.policyContext()
        XCTAssertTrue(policy.contains("lfit"))
        XCTAssertFalse(policy.contains("destinations"))
        let checkpoint = directory.appendingPathComponent("QuestMemory/" + profile.id.uuidString + ".json")
        XCTAssertTrue(FileManager.default.fileExists(atPath: checkpoint.path))
        let evidence = reader.questEvidence
        reader.selectProfile(SaveProfileAtlas(slot: 2))
        await reader.monitor(enabled: false, language: "en") { nil }
        XCTAssertFalse(reader.questEvidence.contains("West Gate"))
        reader.selectProfile(profile)
        await reader.monitor(enabled: false, language: "en") { nil }
        XCTAssertEqual(reader.questEvidence, evidence)
        _ = try await reader.reviewBatch(&batch) { XCTFail("Repeated a completed review"); return nil }
    }

    func testLateResponseCannotAnnotateDepartedSave() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let reader = GameTextReader(directory: directory)
        let first = SaveProfileAtlas(slot: 1)
        reader.selectProfile(first)
        try await see("Eastern ferry", in: reader)
        var batch = GameTextReader.ReviewBatch()
        var client = NotebookReviewClient(resident: resident, record: { _ in })
        client.post = { _, _ in
            reader.selectProfile(SaveProfileAtlas(slot: 2))
            return try self.reply(#"{"readings":[{"id":0,"text":"Eastern ferry","label":"sign"}]}"#)
        }
        do {
            _ = try await reader.reviewBatch(&batch) { client }
            XCTFail("Accepted a reply after switching saves")
        } catch is CancellationError {}
        reader.selectProfile(first)
        await reader.monitor(enabled: false, language: "en") { nil }
        XCTAssertNil(try XCTUnwrap(reader.memory.first).interpretation)
    }

    func testLiveResidentReviewsAnIsolatedNotebookWhenRequested() async throws {
        guard ProcessInfo.processInfo.environment["HKV_TEST_NOTEBOOK_OLLAMA"] == "1" else {
            throw XCTSkip("Set HKV_TEST_NOTEBOOK_OLLAMA with a supported model resident")
        }
        let inventory = try await ThinkingInventory.resident(preferred: .gemma)
        let resident = try XCTUnwrap(inventory)
        let reader = GameTextReader(notebook: GameTextNotebook())
        let passage = "Take the City Crest to the gatekeeper in Dirtmouth."
        try await see(passage, in: reader)
        var messages = [ThinkingInspector.MessageKind]()
        let client = NotebookReviewClient(resident: resident, record: { messages.append($0.kind) })
        var batch = GameTextReader.ReviewBatch()
        _ = try await reader.reviewBatch(&batch) { client }
        XCTAssertEqual(messages, [.transcription, .questNotes])
        XCTAssertEqual(reader.transcript, passage)
        XCTAssertEqual(reader.memory.first?.interpretation?.model, resident.model.rawValue)
        XCTAssertTrue(reader.questEvidence.contains("[R1 · Game capture]"))
        XCTAssertTrue(reader.questEvidence.contains(#""sources":[1]"#), reader.questEvidence)
        _ = try await reader.reviewBatch(&batch) { XCTFail("An unchanged journal repeated inference"); return nil }
    }

    func testConservativeTranscriptionAndEnglishInspectedInstructions() {
        XCTAssertEqual(GameTextCleanup.conservativeText("Collect SOUL", raw: "Collect SOLIL"), "Collect SOUL")
        XCTAssertEqual(GameTextCleanup.conservativeText("Map 35", raw: "Map 55"), "Map 55")
        XCTAssertEqual(GameTextCleanup.conservativeText("Collect the map", raw: "Map"), "Map")
        let page = "Listen to the ancients and take care in the dark. HOLD A to restore health."
        XCTAssertTrue(GameTextCleanup.hasControlInstruction(page, passage: true, language: "en-GB"))
        XCTAssertFalse(GameTextCleanup.hasControlInstruction(page, passage: false, language: "en"))
        XCTAssertFalse(GameTextCleanup.hasControlInstruction(page, passage: true, language: "fr"))
    }
}
