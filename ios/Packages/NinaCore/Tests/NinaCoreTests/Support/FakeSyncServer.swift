import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import NinaCore

/// Servidor de sync falso (em memória) atrás do `StubURLProtocol`. Imita o essencial do BE-004: idempotência por
/// `mutation_id` (`DUPLICATE`), `version` por entidade, resolução por campo (`MERGED`/`LWW_CLIENT_WON`) pela ordem de
/// chegada, tombstones, cursor opaco (snapshot paginado + delta), `403 ACCESS_REVOKED` e `410` de cursor expirado.
/// Vários "aparelhos" (motores) podem falar com o mesmo servidor: é o que faz os testes de convergência.
final class FakeSyncServer: @unchecked Sendable {
    struct Stored {
        var entityType: String
        var babyId: String
        var version: Int
        var fields: [String: Any]
        var fieldVersions: [String: Int]
        var deleted: Bool
    }

    struct Forced {
        var code: String
        var retryable: Bool
        var once: Bool
    }

    private let lock = NSLock()
    private var entities: [String: Stored] = [:]
    private var log: [(seq: Int, id: String)] = []
    private var seq = 0
    private var seen: [String: Int] = [:]

    // Observação (lida pelos testes)
    private(set) var pushLog: [[String]] = []
    private(set) var pullLog: [String?] = []

    // Comportamentos injetáveis (definidos pelos testes antes de sincronizar)
    var networkDown = false
    /// O servidor aplica o lote e a resposta se perde (queda de conexão): o cliente precisa reenviar sem duplicar.
    var dropNextPushResponse = false
    var pushScript: [StubResponse] = []
    var pullScript: [StubResponse] = []
    var forced: [String: Forced] = [:]
    var maxMutationsPerPush: Int?
    var badEntityIds: Set<String> = []
    var revokedBabies: Set<String> = []
    var expireCursors = false
    var pageSize: Int?

    // MARK: Consulta

    var liveIds: [String] {
        lock.lock(); defer { lock.unlock() }
        return entities.filter { !$0.value.deleted }.keys.sorted()
    }

    func stored(_ id: UUID) -> Stored? {
        lock.lock(); defer { lock.unlock() }
        return entities[id.uuidString.lowercased()]
    }

    func field(_ id: UUID, _ name: String) -> Any? { stored(id)?.fields[name] }

    /// Simula a expiração da retenção de tombstones: some do servidor sem deixar rastro no feed.
    func purge(_ id: UUID) {
        lock.lock(); defer { lock.unlock() }
        let key = id.uuidString.lowercased()
        entities[key] = nil
        log.removeAll { $0.id == key }
    }

    // MARK: Entrada

    func handle(_ request: RecordedRequest) throws -> StubResponse {
        lock.lock(); defer { lock.unlock() }
        if networkDown { throw URLError(.notConnectedToInternet) }
        switch request.path {
        case "/v1/sync/push": return try push(request)
        case "/v1/sync/pull": return pull(request)
        default: return .problem(404, code: "NOT_FOUND")
        }
    }

    private func json(_ object: Any) -> StubResponse {
        // swiftlint:disable:next force_try
        let data = try! JSONSerialization.data(withJSONObject: object, options: [.sortedKeys])
        return StubResponse(status: 200, json: String(decoding: data, as: UTF8.self))
    }

    // MARK: Push

    private func push(_ request: RecordedRequest) throws -> StubResponse {
        guard let body = request.bodyJSON, let items = body["mutations"] as? [[String: Any]] else {
            return .problem(400, code: "VALIDATION_FAILED")
        }
        pushLog.append(items.compactMap { $0["mutation_id"] as? String })
        if !pushScript.isEmpty { return pushScript.removeFirst() }
        if let max = maxMutationsPerPush, items.count > max { return .problem(413, code: "PAYLOAD_TOO_LARGE") }
        if items.contains(where: { badEntityIds.contains($0["entity_id"] as? String ?? "") }) {
            return .problem(400, code: "VALIDATION_FAILED")
        }
        let results = items.map { apply($0) }
        if dropNextPushResponse {
            dropNextPushResponse = false
            throw URLError(.networkConnectionLost)
        }
        return json(["server_time": "2026-10-08T18:10:03Z", "results": results])
    }

    private func rejected(_ mutation: [String: Any], _ code: String, retryable: Bool, status: Int = 422) -> [String: Any] {
        ["mutation_id": mutation["mutation_id"] as? String ?? "", "status": "REJECTED",
         "entity_type": mutation["entity_type"] as? String ?? "", "entity_id": mutation["entity_id"] as? String ?? "",
         "retryable": retryable,
         "problem": ["type": "https://api.nina.app/problems/x", "title": "t", "status": status, "code": code]]
    }

    private func apply(_ mutation: [String: Any]) -> [String: Any] {
        let mutationId = mutation["mutation_id"] as? String ?? ""
        let id = mutation["entity_id"] as? String ?? ""
        let baby = mutation["baby_id"] as? String ?? ""
        let type = mutation["entity_type"] as? String ?? ""
        if revokedBabies.contains(baby) { return rejected(mutation, "ACCESS_REVOKED", retryable: false, status: 403) }
        if let version = seen[mutationId] {
            var result = base(mutation, status: "DUPLICATE", version: version)
            result["entity"] = entityJSON(id) ?? NSNull()
            return result
        }
        if let force = forced[id] {
            if force.once { forced[id] = nil }
            return rejected(mutation, force.code, retryable: force.retryable)
        }
        switch mutation["op"] as? String ?? "" {
        case "CREATE": return create(mutation, id: id, baby: baby, type: type)
        case "UPDATE": return update(mutation, id: id)
        default: return delete(mutation, id: id)
        }
    }

    private func base(_ mutation: [String: Any], status: String, version: Int) -> [String: Any] {
        ["mutation_id": mutation["mutation_id"] as? String ?? "", "status": status,
         "entity_type": mutation["entity_type"] as? String ?? "", "entity_id": mutation["entity_id"] as? String ?? "",
         "version": version, "resolution": "NONE"]
    }

    private func record(_ id: String, mutation: [String: Any]) {
        seq += 1
        log.append((seq, id))
        seen[mutation["mutation_id"] as? String ?? ""] = entities[id]?.version ?? 0
    }

    private func create(_ mutation: [String: Any], id: String, baby: String, type: String) -> [String: Any] {
        if entities[id] != nil { return rejected(mutation, "ENTITY_ID_UNAVAILABLE", retryable: false, status: 409) }
        let data = mutation["data"] as? [String: Any] ?? [:]
        entities[id] = Stored(entityType: type, babyId: baby, version: 1, fields: data,
                              fieldVersions: Dictionary(uniqueKeysWithValues: data.keys.map { ($0, 1) }), deleted: false)
        record(id, mutation: mutation)
        return base(mutation, status: "APPLIED", version: 1)
    }

    private func update(_ mutation: [String: Any], id: String) -> [String: Any] {
        guard var stored = entities[id] else { return rejected(mutation, "ENTITY_NOT_FOUND", retryable: false, status: 404) }
        if stored.deleted { return rejected(mutation, "ENTITY_DELETED", retryable: false, status: 409) }
        let baseVersion = mutation["base_version"] as? Int ?? 0
        let data = mutation["data"] as? [String: Any] ?? [:]
        // Mesmo campo alterado depois da versão que o cliente conhecia: conflito (ordem de chegada: o cliente vence).
        let conflicts = data.keys.sorted().filter { (stored.fieldVersions[$0] ?? 0) > baseVersion }
            .map { ["field": $0, "kept": "CLIENT"] }
        let concurrent = baseVersion < stored.version
        stored.version += 1
        for (key, value) in data {
            stored.fields[key] = value
            stored.fieldVersions[key] = stored.version
        }
        entities[id] = stored
        record(id, mutation: mutation)
        var result = base(mutation, status: "APPLIED", version: stored.version)
        if !conflicts.isEmpty {
            result["resolution"] = "LWW_CLIENT_WON"
            result["conflicts"] = conflicts
        } else if concurrent {
            result["resolution"] = "MERGED"
        }
        if result["resolution"] as? String != "NONE" { result["entity"] = entityJSON(id) }
        return result
    }

    private func delete(_ mutation: [String: Any], id: String) -> [String: Any] {
        guard var stored = entities[id] else { return rejected(mutation, "ENTITY_NOT_FOUND", retryable: false, status: 404) }
        if stored.deleted { return rejected(mutation, "ENTITY_DELETED", retryable: false, status: 409) }
        stored.deleted = true
        stored.version += 1
        entities[id] = stored
        record(id, mutation: mutation)
        if stored.entityType == "SLEEP_SESSION" {
            // Os despertares saem junto com a sessão (ADR-0009).
            for (wakeId, wake) in entities where wake.entityType == "WAKE_EVENT" && !wake.deleted
                && wake.fields["sleep_session_id"] as? String == id {
                var gone = wake
                gone.deleted = true
                gone.version += 1
                entities[wakeId] = gone
                seq += 1
                log.append((seq, wakeId))
            }
        }
        return base(mutation, status: "APPLIED", version: stored.version)
    }

    // MARK: Entidade canônica

    private func entityJSON(_ id: String) -> [String: Any]? {
        guard let stored = entities[id] else { return nil }
        var entity = stored.fields
        entity["id"] = id
        entity["baby_id"] = stored.babyId
        entity["version"] = stored.version
        entity["created_at"] = "2026-10-08T15:00:00Z"
        entity["updated_at"] = "2026-10-08T15:00:00Z"
        if stored.entityType != "WAKE_EVENT" {
            let user: [String: Any] = ["id": Fixtures.userId.uuidString.lowercased(), "display_name": "Ana"]
            entity["created_by"] = user
            entity["last_modified_by"] = user
            let kinds = ["SLEEP_SESSION": "SLEEP", "FEEDING_SESSION": "FEEDING", "PUMPING_SESSION": "PUMPING",
                         "DIAPER_EVENT": "DIAPER"]
            entity["event_type"] = kinds[stored.entityType] ?? "UNKNOWN"
        }
        return entity
    }

    // MARK: Pull

    private func pull(_ request: RecordedRequest) -> StubResponse {
        let items = URLComponents(url: request.url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        func value(_ name: String) -> String? { items.first { $0.name == name }?.value }
        let baby = value("baby_id") ?? ""
        let cursor = value("cursor")
        pullLog.append(cursor)
        if !pullScript.isEmpty { return pullScript.removeFirst() }
        if revokedBabies.contains(baby) { return .problem(403, code: "ACCESS_REVOKED") }
        let limit = min(Int(value("limit") ?? "") ?? 200, pageSize ?? 200)

        guard let cursor else {
            expireCursors = false
            return snapshotPage(baby: baby, offset: 0, head: seq, limit: limit)
        }
        if expireCursors || !(cursor.hasPrefix("c") || cursor.hasPrefix("s")) {
            return .problem(410, code: "SYNC_CURSOR_EXPIRED", extra: ",\"resync_required\":true")
        }
        if cursor.hasPrefix("s") {
            let parts = cursor.dropFirst().split(separator: ".").compactMap { Int($0) }
            guard parts.count == 2 else { return .problem(410, code: "SYNC_CURSOR_EXPIRED") }
            return snapshotPage(baby: baby, offset: parts[0], head: parts[1], limit: limit)
        }
        return deltaPage(baby: baby, since: Int(cursor.dropFirst()) ?? 0, limit: limit)
    }

    private func page(mode: String, baby: String, changes: [[String: Any]], hasMore: Bool, next: String) -> StubResponse {
        json(["mode": mode, "baby_id": baby, "server_time": "2026-10-08T18:10:03Z", "has_more": hasMore,
              "next_cursor": next, "changes": changes])
    }

    private func upsert(_ id: String) -> [String: Any] {
        let stored = entities[id]
        return ["op": "UPSERT", "entity_type": stored?.entityType ?? "", "entity_id": id,
                "version": stored?.version ?? 0, "entity": entityJSON(id) ?? NSNull()]
    }

    private func snapshotPage(baby: String, offset: Int, head: Int, limit: Int) -> StubResponse {
        let live = entities.filter { !$0.value.deleted && $0.value.babyId == baby }.keys.sorted()
        let end = min(live.count, offset + limit)
        let slice = offset < end ? Array(live[offset..<end]) : []
        let hasMore = end < live.count
        return page(mode: "SNAPSHOT", baby: baby, changes: slice.map { upsert($0) }, hasMore: hasMore,
                    next: hasMore ? "s\(end).\(head)" : "c\(head)")
    }

    private func deltaPage(baby: String, since: Int, limit: Int) -> StubResponse {
        var lastSeq: [String: Int] = [:]
        for entry in log where entry.seq > since && entities[entry.id]?.babyId == baby { lastSeq[entry.id] = entry.seq }
        let ordered = lastSeq.sorted { $0.value < $1.value }
        let slice = Array(ordered.prefix(limit))
        let hasMore = ordered.count > slice.count
        let changes: [[String: Any]] = slice.map { id, _ in
            guard let stored = entities[id], stored.deleted else { return upsert(id) }
            return ["op": "TOMBSTONE", "entity_type": stored.entityType, "entity_id": id, "version": stored.version,
                    "deleted_at": "2026-10-08T18:00:00Z"]
        }
        return page(mode: "DELTA", baby: baby, changes: changes, hasMore: hasMore,
                    next: "c\(hasMore ? (slice.last?.value ?? since) : seq)")
    }
}

/// Aparelho de teste: banco local em memória + repositório + motor, falando com o `FakeSyncServer` via `StubServer`.
final class SyncDevice: @unchecked Sendable {
    let store: InMemoryTrackingStore
    let clock: TestClock
    let repository: DefaultEventRepository
    let engine: NetworkSyncEngine
    let events: EngineEvents
    let ids: PrefixedIds
    let deviceId: UUID
    private let prefix: String
    private let babyIds: [UUID]

    /// `undoHold = 0`: a exclusão pode ser enviada de imediato (a janela de "Desfazer" tem teste próprio).
    init(prefix: String, clock: TestClock = TestClock(), store: InMemoryTrackingStore = InMemoryTrackingStore(),
         babyIds: [UUID] = [Fixtures.babyId], ids: PrefixedIds? = nil, deviceId: UUID = UUID()) {
        let generator = ids ?? PrefixedIds(prefix: prefix)
        let recorder = EngineEvents()
        let environment = TestEnvironment()
        self.prefix = prefix
        self.clock = clock
        self.store = store
        self.babyIds = babyIds
        self.deviceId = deviceId
        self.ids = generator
        self.events = recorder
        self.repository = DefaultEventRepository(store: store, deviceId: deviceId, now: clock.provider,
                                                 makeId: { generator.next() }, author: { TrackingFixtures.author },
                                                 undoHold: 0)
        self.engine = NetworkSyncEngine(client: environment.client, store: store, deviceId: deviceId,
                                        babyIds: { babyIds }, now: clock.provider, policy: RetryPolicy(),
                                        onEvent: { recorder.record($0) })
    }

    /// "Reiniciar o app": mesmo banco local, motor novo (sem estado em memória).
    func restarted() -> SyncDevice {
        SyncDevice(prefix: prefix, clock: clock, store: store, babyIds: babyIds, ids: ids, deviceId: deviceId)
    }

    var context: TrackingContext { TrackingFixtures.context() }

    func diaper(minutesAgo: Double = 1, type: DiaperType = .wet) async throws -> TrackedEvent {
        try await repository.create(.diaper(occurredAt: clock.now.addingTimeInterval(-minutesAgo * 60), type: type, notes: nil),
                                    context: context)
    }

    @discardableResult
    func sync() async -> SyncOutcome { await engine.syncNow(babyId: nil) }
}

/// UUIDs previsíveis com prefixo por aparelho (dois aparelhos nunca geram o mesmo id).
final class PrefixedIds: @unchecked Sendable {
    private let lock = NSLock()
    private let prefix: String
    private var counter = 0

    init(prefix: String) { self.prefix = prefix }

    func next() -> UUID {
        lock.lock(); defer { lock.unlock() }
        counter += 1
        let tag = String(format: "%08lx", prefix.unicodeScalars.reduce(0) { ($0 &* 31) &+ Int($1.value) } & 0xFFFF_FFFF)
        return UUID(uuidString: "\(tag)-0000-4000-8000-\(String(format: "%012ld", counter))")!
    }
}

final class EngineEvents: @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: [SyncEngineEvent] = []
    func record(_ event: SyncEngineEvent) { lock.lock(); recorded.append(event); lock.unlock() }
    var all: [SyncEngineEvent] { lock.lock(); defer { lock.unlock() }; return recorded }
}
