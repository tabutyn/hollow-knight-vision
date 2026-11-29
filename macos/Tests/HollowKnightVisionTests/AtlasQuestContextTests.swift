import XCTest
@testable import HollowKnightVision

@MainActor
final class AtlasQuestContextTests: XCTestCase {
    private func row(_ text: String, _ context: String = "King's Pass") -> RememberedGameText {
        .init(id: text, text: text, context: context, language: "en", date: Date())
    }

    func testOnlyNewEvidenceUpdatesTheSavedNotesAndCorrectionsReplay() async throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let url = directory.appendingPathComponent("save.json")
        let context = AtlasQuestContext(notebookURL: url)
        let first = row("A ferry travels east.")
        let second = row("The eastern ferry is closed.")
        let lead = AtlasQuestNotes(destinations: [.init(text: "Investigate the eastern ferry.", sources: [1])])
        _ = try await context.prepare(AtlasQuestLog([first])) { old, batch in
            XCTAssertTrue(old.all.isEmpty)
            XCTAssertEqual(batch.map(\.source), [1])
            return lead
        }
        let reopened = AtlasQuestContext(notebookURL: url)
        let blocked = AtlasQuestNotes(unknowns: [.init(text: "Find when the eastern ferry reopens.", sources: [1, 2])])
        _ = try await reopened.prepare(AtlasQuestLog([first, second])) { old, batch in
            XCTAssertEqual(old, lead)
            XCTAssertEqual(batch.map(\.source), [2])
            return blocked
        }
        let unchanged = try await reopened.prepare(AtlasQuestLog([first, second])) { _,_ in
            XCTFail("Repeated inference for an unchanged notebook"); return .init()
        }
        XCTAssertTrue(unchanged.contains(blocked.json))
        _ = try await reopened.prepare(AtlasQuestLog([row("A lift travels west."), second])) { old, batch in
            XCTAssertTrue(old.all.isEmpty)
            XCTAssertEqual(batch.map(\.source), [1, 2])
            return .init()
        }
    }

    func testLongJournalPagesAndRejectedCitationsNeverAdvancePastUnprocessedText() async throws {
        let journal = AtlasQuestLog([row(String(repeating: "古", count: 1700))])
        let context = AtlasQuestContext(notebookURL: nil)
        do {
            _ = try await context.prepare(journal) { _,_ in .init(quests: [.init(text: "Go east.", sources: [999])]) }
            XCTFail("Accepted an invented source")
        } catch { XCTAssertFalse(error is CancellationError) }
        var pages = [[String]]()
        let selection = try await context.prepare(journal) { _, batch in
            pages.append(batch.map(\.line))
            return .init()
        }
        XCTAssertGreaterThan(pages.count, 1)
        XCTAssertEqual(pages.flatMap { $0 }, journal.excerpts.map(\.line))
        XCTAssertTrue(selection.contains("/" + String(journal.excerpts.count) + " excerpts"))
        XCTAssertLessThan(selection.utf8.count, 1500)
    }

    func testGoalRetrievesAnOldClueWithinTheEvidenceBudget() throws {
        let rows = [row("The stag station is beyond the lever.")] + (1...35).map { row("Ordinary passage number " + String($0)) }
        let evidence = AtlasQuestLog(rows).selectionEvidence(.init(), goal: "Find the stag station")
        XCTAssertTrue(evidence.contains("[R1 · King's Pass]"))
        XCTAssertLessThan(evidence.utf8.count, 1500)
    }

    func testBareInteractionCueRemainsVisibleInHistoryWithoutBecomingAQuest() async throws {
        let context = AtlasQuestContext(notebookURL: nil)
        let first = row("INSPECT")
        let memory = try await context.prepare(AtlasQuestLog([first])) { _,_ in
            XCTFail("A button prompt created a quest update"); return .init()
        }
        XCTAssertTrue(memory.contains("[R1 · King's Pass] INSPECT"))
        let fact = row("The eastern ferry is closed.")
        let old = AtlasQuestNotes(unknowns: [.init(text: "When does the ferry open?", sources: [2])])
        _ = try await context.prepare(AtlasQuestLog([first, fact])) { _,page in
            XCTAssertEqual(page.map(\.source), [2]); return old
        }
        let updated = AtlasQuestLog([first, fact, row("The west gate is open.")])
        do {
            _ = try await context.prepare(updated) { _,_ in .init(destinations: [.init(text: "West gate", sources: [2])]) }
            XCTFail("Used an earlier ferry citation to justify a new gate")
        } catch { XCTAssertFalse(error is CancellationError) }
    }

    func testDestinationNeedsMoreThanTheRoomLabel() async throws {
        let context = AtlasQuestContext(notebookURL: nil)
        let notes = AtlasQuestNotes(destinations: [.init(text: "Dirtmouth", sources: [1])])
        let seen = try await context.prepare(AtlasQuestLog([row("A gate leads east.", "Dirtmouth")])) { _,_ in notes }
        XCTAssertTrue(seen.contains("\"destinations\":[]"))
        let confirmed = try await context.prepare(AtlasQuestLog([row("Return to Dirtmouth.", "Dirtmouth")])) { _,_ in notes }
        XCTAssertTrue(confirmed.contains(notes.json))
    }

    func testCancelledUpdateCannotReplaceNotes() async throws {
        let context = AtlasQuestContext(notebookURL: nil)
        let journal = AtlasQuestLog([row("Go west")])
        do {
            _ = try await context.prepare(journal) { _,_ in context.invalidate(); return .init() }
            XCTFail("Accepted a superseded update")
        } catch is CancellationError {}
        _ = try await context.prepare(journal) { old, page in
            XCTAssertTrue(old.all.isEmpty); XCTAssertEqual(page.count, 1)
            return .init()
        }
    }
}
