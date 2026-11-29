import Foundation

/// Uses the server and context size that reported this model as resident.
@MainActor
struct NotebookReviewClient {
    let resident: ThinkingInventory.Resident
    var record: (ThinkingInspector.SentMessage) -> Void
    var post: (URL, [String: Any]) async throws -> Data = { url, body in
        try await OllamaHTTP.post(url, body: body, timeout: 180)
    }

    func request<Result: Decodable>(_ kind: ThinkingInspector.MessageKind, system: String, user: String,
                                    schema: [String: Any], tokens: Int) async throws -> Result {
        try Task.checkCancellation()
        let schemaData = try JSONSerialization.data(withJSONObject: schema, options: [.prettyPrinted, .sortedKeys])
        record(.init(kind: kind, system: system, user: user, schema: String(decoding: schemaData, as: UTF8.self)))
        var options = ["temperature": 0, "num_predict": tokens]
        if let length = resident.contextLength, length > 0 { options["num_ctx"] = length }
        var body: [String: Any] = [
            "model": resident.model.rawValue, "stream": false, "format": schema, "options": options,
            "messages": [["role": "system", "content": system], ["role": "user", "content": user]]]
        if kind == .questNotes { body["keep_alive"] = ThinkingClient.keepAlive }
        let data = try await post(resident.server.appendingPathComponent("chat"), body)
        try Task.checkCancellation()
        let reply = try JSONDecoder().decode(Reply.self, from: data)
        return try JSONDecoder().decode(Result.self, from: Data(reply.message.content.utf8))
    }

    private struct Reply: Decodable { let message: ThinkingClient.Message }
}
