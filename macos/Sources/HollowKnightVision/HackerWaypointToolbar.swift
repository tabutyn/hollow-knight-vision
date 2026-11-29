import SwiftUI

enum WaypointPlacement { case add, move }

struct HackerWaypointToolbar: View {
    @ObservedObject var player: BotPlaybackController
    @ObservedObject var store: AtlasWaypointStore
    let selected: AtlasWaypoint?
    @Binding var placement: WaypointPlacement?
    let feedback: String?
    let select: (AtlasWaypoint) -> Void
    let seek: () -> Void
    let remove: () -> Void

    var body: some View {
        HStack {
            Toggle("Add waypoint", isOn: Binding(get: { placement == .add }, set: { placement = $0 ? .add : nil }))
                .toggleStyle(.button)
            Menu(selected?.name ?? "Select waypoint") {
                ForEach(store.points) { point in
                    Button("\(point.scene) · \(point.name)") { select(point) }
                }
            }
            .fixedSize()
            .disabled(store.points.isEmpty)
            Button("Seek", action: seek).disabled(selected == nil || player.isLoading)
            Button("Stop") { player.stop(reason: "Waypoint seek stopped") }
                .disabled(player.waypointSeek == nil)
            Toggle("Move", isOn: Binding(get: { placement == .move }, set: { placement = $0 ? .move : nil }))
                .toggleStyle(.button).disabled(selected == nil)
            Button("Remove", action: remove).disabled(selected == nil)
            Text(store.issue ?? (placement != nil ? "Click a floor or walk path." : feedback ?? player.status))
                .font(.caption).lineLimit(2)
            Spacer(minLength: 0)
        }
    }
}
