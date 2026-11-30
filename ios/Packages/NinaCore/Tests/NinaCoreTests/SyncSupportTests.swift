import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import NinaCore

/// Decodificação do pull/push, regras puras de aplicação (TrackingState), `Retry-After` e coordenador.
final class SyncSupportTests: XCTestCase {
    override func setUp() {
        super.setUp()
        StubServer.shared.reset()
    }

    override func tearDown() {
        StubServer.shared.reset()
        super.tearDown()
    }

    // MARK: Wire

    func testPullResponseDecodesUpsertTombstoneAndIgnoresForeignEntities() throws {
        let json = """
        {"mode":"DELTA","baby_id":"7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21","server_time":"2026-10-08T18:10:03Z",
         "has_more":false,"next_cursor":"eyJ2IjoxfQ.q8Zx","changes":[
          {"op":"UPSERT","entity_type":"DIAPER_EVENT","entity_id":"5e2f0b1a-3c4d-4e5f-9a6b-7c8d9e0f1a2b","version":1,
           "entity":{"event_type":"DIAPER","id":"5e2f0b1a-3c4d-4e5f-9a6b-7c8d9e0f1a2b",
             "baby_id":"7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21","version":1,"tz":"America/Sao_Paulo",
             "created_at":"2026-10-08T17:55:01Z","updated_at":"2026-10-08T17:55:01Z",
             "created_by":{"id":"3c1c0d0e-5b61-4d6e-8a3a-0a0c5d1d9f01","display_name":"Ana"},
             "last_modified_by":{"id":"3c1c0d0e-5b61-4d6e-8a3a-0a0c5d1d9f01","display_name":"Ana"},
             "occurred_at":"2026-10-08T17:54:00Z","diaper_type":"WET"}},
          {"op":"TOMBSTONE","entity_type":"SLEEP_SESSION","entity_id":"1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d",
           "version":4,"deleted_at":"2026-10-08T18:00:00Z"},
          {"op":"UPSERT","entity_type":"SLEEP_PREDICTION","entity_id":"1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5e",
           "version":1,"entity":{"anything":true}},
          {"op":"FUTURE_OP","entity_type":"DIAPER_EVENT","entity_id":"1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5f","version":1}
        ]}
        """
        let response = try NinaJSON.makeDecoder().decode(PullResponse.self, from: Data(json.utf8))
        XCTAssertEqual(response.nextCursor, "eyJ2IjoxfQ.q8Zx")
        XCTAssertEqual(response.changes.count, 4)
        let changes = response.changes.compactMap(\.pulledChange)
        XCTAssertEqual(changes.count, 2, "predição e op desconhecida são ignoradas; o cursor avança mesmo assim")
        let diaper = try XCTUnwrap(changes[0].event)
        XCTAssertEqual(diaper.kind, .diaper)
        XCTAssertEqual(diaper.diaperType, .wet)
        XCTAssertEqual(diaper.syncStatus, .synced)
        XCTAssertEqual(diaper.createdBy?.displayName, "Ana")
        XCTAssertTrue(changes[1].isTombstone)
        XCTAssertEqual(changes[1].version, 4)
    }

    func testWakeEntityMapsToLocalWakeWithoutTz() throws {
        let json = """
        {"id":"4c1b7d52-9a0e-4f3b-8d21-5e6f7a8b9c0d","baby_id":"7d0a5c9e-1c0b-4d3a-b5f4-2f9d0e6a8b21",
         "sleep_session_id":"0b8f1a52-6f3e-4a0c-8f86-6c3d7a3c1a10","started_at":"2026-10-08T05:10:00Z",
         "ended_at":"2026-10-08T05:25:00Z","duration_seconds":900,"source":"INFERRED","version":2,
         "created_at":"2026-10-08T08:00:00Z","updated_at":"2026-10-08T08:00:00Z"}
        """
        let entity = try NinaJSON.makeDecoder().decode(WireEntity.self, from: Data(json.utf8))
        let wake = try XCTUnwrap(entity.toTrackedEvent(kind: .wake))
        XCTAssertEqual(wake.kind, .wake)
        XCTAssertEqual(wake.wakeSource, .inferred)
        XCTAssertEqual(wake.endAt?.timeIntervalSince(wake.startAt), 900)
        XCTAssertNil(entity.toTrackedEvent(kind: .sleep), "tipo errado (sem sleep_type) não vira registro")
    }

    func testEntityWithGarbageFieldDoesNotBreakTheWholePushResponse() throws {
        let json = """
        {"server_time":"2026-10-08T18:10:03Z","results":[
          {"mutation_id":"9c1d2e3f-0a1b-4c2d-8e3f-1a2b3c4d5e01","status":"DUPLICATE","entity_type":"DIAPER_EVENT",
           "entity_id":"5e2f0b1a-3c4d-4e5f-9a6b-7c8d9e0f1a2b","version":2,"entity":"not-an-object"}]}
        """
        let response = try NinaJSON.makeDecoder().decode(PushResponse.self, from: Data(json.utf8))
        XCTAssertEqual(response.results[0].status, .duplicate)
        XCTAssertNil(response.results[0].itemResult().entity)
    }

    // MARK: Regras puras

    private func state(with event: TrackedEvent, mutations: [QueuedMutation] = []) -> TrackingState {
        TrackingState(events: [event.id: event], queue: MutationQueueState(mutations: mutations))
    }

    private func edit(_ event: TrackedEvent, state: MutationState = .pending) -> QueuedMutation {
        QueuedMutation(op: .update, entityType: .diaperEvent, entityId: event.id, babyId: event.babyId, baseVersion: event.version,
                       clientCreatedAt: event.startAt, deviceId: UUID(), data: .object(["notes": .string("x")]), state: state)
    }

    func testPulledUpsertDoesNotOverwriteLocalPendingEdit() {
        var local = TrackingFixtures.event(kind: .diaper, version: 1, status: .pending)
        local.notes = "local"
        var incoming = local
        incoming.notes = "servidor"
        incoming.version = 2
        var current = state(with: local, mutations: [edit(local)])
        current.applyPulled(PulledChange(entityId: local.id, version: 2, event: incoming))
        XCTAssertEqual(current.events[local.id]?.notes, "local")
    }

    func testPulledUpsertIsIdempotentAndIgnoresStaleVersions() {
        var local = TrackingFixtures.event(kind: .diaper, version: 3)
        local.notes = "novo"
        var stale = local
        stale.notes = "velho"
        stale.version = 2
        var current = state(with: local)
        current.applyPulled(PulledChange(entityId: local.id, version: 2, event: stale))
        XCTAssertEqual(current.events[local.id]?.notes, "novo")
        var same = local
        same.notes = "reaplicado"
        current.applyPulled(PulledChange(entityId: local.id, version: 3, event: same))
        current.applyPulled(PulledChange(entityId: local.id, version: 3, event: same))
        XCTAssertEqual(current.events[local.id]?.notes, "reaplicado")
        XCTAssertEqual(current.events.count, 1)
    }

    func testTombstoneRemovesUnlessAnActiveMutationExists() {
        let event = TrackingFixtures.event(kind: .diaper, version: 1)
        var active = state(with: event, mutations: [edit(event)])
        active.applyPulled(PulledChange(entityId: event.id, version: 2, event: nil))
        XCTAssertNotNil(active.events[event.id], "o push responde ENTITY_DELETED e resolve")

        var onlyRejected = state(with: event, mutations: [edit(event, state: .rejected)])
        onlyRejected.applyPulled(PulledChange(entityId: event.id, version: 2, event: nil))
        XCTAssertNil(onlyRejected.events[event.id])
        XCTAssertTrue(onlyRejected.queue.mutations.isEmpty)

        var plain = state(with: event)
        plain.applyPulled(PulledChange(entityId: event.id, version: 2, event: nil))
        XCTAssertNil(plain.events[event.id])
    }

    func testTombstoneOfSleepRemovesItsWakes() {
        let sleep = TrackingFixtures.event(kind: .sleep, version: 1)
        var wake = TrackingFixtures.event(kind: .wake, version: 1)
        wake.sleepSessionId = sleep.id
        var current = TrackingState(events: [sleep.id: sleep, wake.id: wake])
        current.applyPulled(PulledChange(entityId: sleep.id, version: 2, event: nil))
        XCTAssertTrue(current.events.isEmpty)
    }

    func testDeleteWinsRemovesTheLocalRecord() {
        let event = TrackingFixtures.event(kind: .diaper, version: 1, status: .pending)
        let mutation = edit(event)
        var current = state(with: event, mutations: [mutation])
        current.apply(PushItemResult(mutationId: mutation.mutationId, status: .applied, version: 2, resolution: .deleteWins),
                      now: TrackingFixtures.now)
        XCTAssertNil(current.events[event.id])
    }

    func testCanonicalEntityNotAppliedWhileMoreMutationsAreQueued() {
        var event = TrackingFixtures.event(kind: .diaper, version: 1, status: .pending)
        event.notes = "segunda edição local"
        let first = edit(event)
        let second = edit(event)
        var canonical = event
        canonical.notes = "do servidor"
        canonical.version = 2
        var current = state(with: event, mutations: [first, second])
        current.apply(PushItemResult(mutationId: first.mutationId, status: .applied, version: 2, resolution: .merged,
                                     entity: canonical), now: TrackingFixtures.now)
        XCTAssertEqual(current.events[event.id]?.notes, "segunda edição local")
    }

    // MARK: Armazenamento

    func testResetKeepsRecordsWithMutationsAndDropsCursor() async throws {
        let synced = TrackingFixtures.event(kind: .diaper, version: 1)
        let pendingEvent = TrackingFixtures.event(kind: .diaper, version: 1, status: .pending)
        let store = InMemoryTrackingStore(events: [synced, pendingEvent], mutations: [edit(pendingEvent)])
        try await store.applyPulled([], babyId: Fixtures.babyId, cursor: "c9")
        try await store.resetSyncedState(babyId: Fixtures.babyId)
        let afterSynced = try await store.event(id: synced.id)
        let afterPending = try await store.event(id: pendingEvent.id)
        let cursor = try await store.syncCursor(babyId: Fixtures.babyId)
        XCTAssertNil(afterSynced)
        XCTAssertNotNil(afterPending)
        XCTAssertNil(cursor)
    }

    func testClearRemovesCursorsSoLogoutNeverLeavesAStaleCursor() async throws {
        let store = InMemoryTrackingStore()
        try await store.applyPulled([], babyId: Fixtures.babyId, cursor: "c9")
        try await store.clear(babyId: nil)
        let cursor = try await store.syncCursor(babyId: Fixtures.babyId)
        XCTAssertNil(cursor)
    }

    // MARK: Retry-After

    func testRetryAfterHeaderBecomesProblemEvenWithoutBody() async {
        StubServer.shared.install { _ in StubResponse(status: 429, json: "", headers: ["Retry-After": "45"]) }
        let env = TestEnvironment()
        do {
            _ = try await env.client.send(Endpoint(method: .get, path: "/sync/pull"), as: PullResponse.self)
            XCTFail("deveria falhar")
        } catch let error as APIError {
            guard case .problem(let problem, let status) = error else { return XCTFail("\(error)") }
            XCTAssertEqual(status, 429)
            XCTAssertEqual(problem.code, ProblemCode.rateLimited)
            XCTAssertEqual(problem.retryAfterSeconds, 45)
        } catch {
            XCTFail("\(error)")
        }
    }

    func testRetryAfterHeaderWinsOverBodyAndParsesHttpDate() {
        let now = Date(timeIntervalSince1970: 1_791_471_600)
        let url = URL(string: "https://api.test.invalid/v1/x")!
        let seconds = HTTPURLResponse(url: url, statusCode: 429, httpVersion: nil, headerFields: ["Retry-After": "7"])!
        XCTAssertEqual(APIClient.retryAfter(from: seconds, now: now), 7)
        let date = HTTPURLResponse(url: url, statusCode: 429, httpVersion: nil,
                                   headerFields: ["Retry-After": "Thu, 08 Oct 2026 15:01:00 GMT"])!
        XCTAssertEqual(APIClient.retryAfter(from: date, now: now), 60)
        let junk = HTTPURLResponse(url: url, statusCode: 429, httpVersion: nil, headerFields: ["Retry-After": "soon"])!
        XCTAssertNil(APIClient.retryAfter(from: junk, now: now))
    }

    // MARK: Coordenador

    @MainActor
    func testCoordinatorSchedulesRetriesAndTracksFailure() async {
        let engine = ScriptedEngine(outcomes: [.failed(.generic), .rateLimited(retryAfter: 120),
                                               .completed(sent: 1), .signedOut])
        let delays = DelayRecorder()
        let clock = TestClock()
        let coordinator = SyncCoordinator(engine: engine, store: InMemoryTrackingStore(), now: clock.provider,
                                          sleep: { seconds in
                                              delays.record(seconds)
                                              try await Task.sleep(nanoseconds: 3_600_000_000_000)
                                          })
        _ = await coordinator.runOnce()
        XCTAssertEqual(coordinator.failingSince, clock.now)
        XCTAssertEqual(delays.all.last, 2, "backoff da primeira falha")

        _ = await coordinator.runOnce()
        XCTAssertEqual(delays.all.last, 2, "mantém o alarme mais próximo")
        XCTAssertNotNil(coordinator.failingSince)

        engine.nextAttempt = clock.now.addingTimeInterval(1)
        _ = await coordinator.runOnce()
        XCTAssertNil(coordinator.failingSince, "rodada concluída limpa a falha")
        XCTAssertEqual(coordinator.completionCount, 1)

        let before = delays.all.count
        _ = await coordinator.runOnce()
        XCTAssertEqual(delays.all.count, before, "sem sessão não se agenda nada")
        XCTAssertFalse(coordinator.isSyncing)
    }

    @MainActor
    func testCoordinatorForwardsEngineEvents() {
        let coordinator = SyncCoordinator(engine: ScriptedEngine(outcomes: []), store: InMemoryTrackingStore())
        var revoked: [UUID] = []
        coordinator.onAccessRevoked = { revoked.append($0) }
        coordinator.handle(.accessRevoked(babyId: Fixtures.babyId))
        coordinator.handle(.clockSkew(seconds: 90_000))
        XCTAssertEqual(revoked, [Fixtures.babyId])
        XCTAssertTrue(coordinator.clockSkewDetected)
        coordinator.dismissClockSkew()
        XCTAssertFalse(coordinator.clockSkewDetected)
    }
}

final class ScriptedEngine: SyncEngine, @unchecked Sendable {
    private let lock = NSLock()
    private var outcomes: [SyncOutcome]
    var nextAttempt: Date?

    init(outcomes: [SyncOutcome]) { self.outcomes = outcomes }

    func syncNow(babyId: UUID?) async -> SyncOutcome {
        lock.lock(); defer { lock.unlock() }
        return outcomes.isEmpty ? .completed(sent: 0) : outcomes.removeFirst()
    }

    func nextScheduledAttempt() async -> Date? { nextAttempt }
}

final class DelayRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var recorded: [TimeInterval] = []
    func record(_ value: TimeInterval) { lock.lock(); recorded.append(value); lock.unlock() }
    var all: [TimeInterval] { lock.lock(); defer { lock.unlock() }; return recorded }
}
