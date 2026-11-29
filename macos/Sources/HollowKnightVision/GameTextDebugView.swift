import SwiftUI

struct GameTextDebugView: View {
    @ObservedObject var reader: GameTextReader
    @Binding var enabled: Bool
    @Environment(\.dismiss) private var dismiss
    private enum Source { case screen, log, quests }
    @State private var source = Source.log
    @AppStorage(GameTextReviewTask.enabledKey) private var proofread = false
    @AppStorage(GameTextReviewTask.modelKey) private var preferred = ThinkingModel.gemma
    @AppStorage(GameTextReviewTask.serviceKey) private var separateService = false
    @State private var selected: Int?
    @State private var goalDraft = ""
    @State private var goalIssue: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Game Text Log").font(.title2.bold())
                Spacer()
                Toggle("Read game text", isOn: $enabled)
                if source == .quests {
                    CopyTextButton(title: "Copy quest notes", text: reader.questEvidence)
                } else if source == .log {
                    CopyTextButton(title: "Copy log", text: reader.transcript)
                } else {
                    CopyTextButton(title: "Copy on-screen text", text: reader.scan?.lines.map(\.text).joined(separator: "\n") ?? "")
                }
                Button("Done") { dismiss() }.keyboardShortcut(.cancelAction)
            }
            Picker("Text source", selection: $source) {
                Text("On screen").tag(Source.screen)
                Text("Log (\(reader.entries.count))").tag(Source.log)
                Text("Quest notes").tag(Source.quests)
            }.pickerStyle(.segmented).labelsHidden()
            if let issue = reader.issue { Text(issue).foregroundStyle(.orange).textSelection(.enabled) }
            if source != .screen {
                HStack {
                    Toggle("Proofread game text", isOn: $proofread)
                    if proofread {
                        Picker("Preferred model", selection: $preferred) {
                            ForEach(ThinkingModel.allCases) { Text($0.title).tag($0) }
                        }.fixedSize()
                        Toggle("Separate Llama service", isOn: $separateService)
                    }
                }
                if let status = reader.reviewStatus { Text(status).font(.caption).foregroundStyle(.secondary) }
                Text(reader.profile.map { "Save slot \($0.slot)" } ?? "Before save selection")
                    .font(.headline)
                HStack {
                    TextField("Playthrough goal", text: $goalDraft, prompt: Text(BotSkillPlan.defaultObjective))
                        .onSubmit(saveGoal)
                    Button("Save goal", action: saveGoal).disabled(goalDraft == reader.playthroughGoal)
                }
                if let goalIssue { Text(goalIssue).foregroundStyle(.orange) }
                if source == .quests {
                    SelectableTranscript(text: reader.questEvidence, label: "Quest notes and source readings")
                } else if reader.entries.isEmpty {
                    ContentUnavailableView("No text logged yet", systemImage: "book")
                } else {
                    SelectableTranscript(text: reader.transcript, label: "Game text log")
                    DisclosureGroup("Reading details") {
                        readingDetails
                    }
                }
            } else if enabled, let scan = reader.scan {
                HStack(alignment: .top, spacing: 12) {
                    GeometryReader { area in
                        let scale = min(area.size.width / CGFloat(scan.image.width), area.size.height / CGFloat(scan.image.height))
                        let fitted = CGSize(width: CGFloat(scan.image.width) * scale, height: CGFloat(scan.image.height) * scale)
                        ZStack(alignment: .topLeading) {
                            Image(decorative: scan.image, scale: 1).resizable()
                            ForEach(scan.lines) { line in
                                let box = line.displayRect(in: fitted)
                                Rectangle().stroke(selected == line.id ? Color.orange : Color.yellow, lineWidth: 2)
                                    .frame(width: box.width, height: box.height).offset(x: box.minX, y: box.minY)
                                Text(String(line.id)).font(.caption2.bold()).foregroundStyle(.black)
                                    .padding(.horizontal, 2).background(.yellow)
                                    .offset(x: max(0, box.minX - 14), y: max(0, box.minY - 10))
                            }
                        }
                        .frame(width: fitted.width, height: fitted.height)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                    }
                    .background(.black)
                    VStack(alignment: .leading, spacing: 8) {
                        Text("\(scan.lines.count) lines · \(scan.milliseconds, specifier: "%.0f") ms").font(.caption)
                        if scan.lines.isEmpty { Text("No text detected in this frame.").foregroundStyle(.secondary) }
                        ScrollView {
                            VStack(alignment: .leading, spacing: 8) {
                                ForEach(scan.lines) { line in
                                    HStack(alignment: .firstTextBaseline) {
                                        Button(String(line.id)) { selected = line.id }
                                        Text(line.text).textSelection(.enabled)
                                        Spacer()
                                        Text("\(Int(line.confidence * 100))%").font(.caption).foregroundStyle(.secondary)
                                    }
                                }
                            }
                        }
                    }.frame(width: 260)
                }
            } else {
                ContentUnavailableView(enabled ? "Waiting for a game frame" : "Text reading is off", systemImage: "text.viewfinder")
            }
            Spacer(minLength: 0)
        }
        .padding(18)
        .onChange(of: reader.profile, initial: true) { _, _ in
            goalDraft = reader.playthroughGoal
            goalIssue = nil
        }
        .frame(minWidth: 720, idealWidth: 900, minHeight: 380, idealHeight: 520)
    }

    private func saveGoal() {
        do {
            try reader.setPlaythroughGoal(goalDraft)
            goalDraft = reader.playthroughGoal
            goalIssue = nil
        } catch {
            goalIssue = "Could not save the playthrough goal. " + error.localizedDescription
        }
    }

    private var readingDetails: some View {
        List(reader.entries) { record in
            let entry = record.reading
            VStack(alignment: .leading, spacing: 4) {
                Text(entry.isPassage == true ? "Recorded passage" : "Notebook text").font(.caption.bold())
                Text(entry.displayText).textSelection(.enabled)
                if entry.text != entry.displayText {
                    DisclosureGroup("First OCR reading") { Text(entry.text).textSelection(.enabled) }
                }
                if let annotation = entry.interpretation {
                    DisclosureGroup("Model annotation") {
                        Text(annotation.displayLabel + " · " + annotation.text).textSelection(.enabled)
                    }
                }
                Text("\(record.contexts.joined(separator: " · ")) · \(record.updated.formatted())")
                    .font(.caption).foregroundStyle(.secondary)
            }
            .padding(.vertical, 4)
        }
    }

}

/// Keep reviewing when the Log window closes. Interactive Thinking gets priority.
struct GameTextReviewTask: ViewModifier {
    static let enabledKey = "HollowKnightVision.notebook.proofread"
    static let modelKey = "HollowKnightVision.notebook.reviewModel"
    static let serviceKey = "HollowKnightVision.notebook.reviewSeparateLlama"
    let reader: GameTextReader
    @ObservedObject var session: ThinkingModelSession
    let inspector: ThinkingInspector
    let capturingText: Bool
    let profile: SaveProfileAtlas?
    @AppStorage(Self.enabledKey) private var enabled = false
    @AppStorage(Self.modelKey) private var preferred = ThinkingModel.gemma
    @AppStorage(Self.serviceKey) private var separateService = false

    private struct Configuration: Equatable {
        let enabled: Bool
        let model: ThinkingModel
        let separate: Bool
        let profile: SaveProfileAtlas?
    }

    func body(content: Content) -> some View {
        let available = session.state != .loading(session.model) && !session.answering
        let settings = Configuration(enabled: enabled && capturingText && available, model: preferred,
                                     separate: separateService, profile: profile)
        content.task(id: settings) {
            reader.selectProfile(settings.profile)
            await reader.monitorReview(enabled: settings.enabled) {
                let resident = try await ThinkingInventory.resident(preferred: settings.model, useCompatibilityService: settings.separate)
                return resident.map { NotebookReviewClient(resident: $0, record: inspector.record) }
            }
        }
    }
}
