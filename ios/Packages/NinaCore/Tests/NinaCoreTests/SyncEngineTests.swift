import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import NinaCore

/// Motor de sync de rede (IOS-003) contra um servidor falso em memória (`FakeSyncServer` + `StubURLProtocol`).
/// Nada toca a rede real. Aparelhos distintos (`SyncDevice`) compartilham o mesmo servidor.
final class SyncEngineTests: XCTestCase {
    private var server: FakeSyncServer!
    private let baby = Fixtures.babyId

    override func setUp() {
        super.setUp()
        server = FakeSyncServer()
        let server = server!
        StubServer.shared.install { try server.handle($0) }
    }

    override func tearDown() {
        StubServer.shared.reset()
        super.tearDown()
    }

    private func notes(_ text: String) -> EventChanges {
        var changes = EventChanges()
        changes.notes = .set(text)
        return changes
    }

    // MARK: Push

    func testHappyPushSendsOneBatchAppliesQueueAndMarksEventsSynced() async throws {
        let a = SyncDevice(prefix: "a")
        let first = try await a.diaper()
        let second = try await a.repository.create(
            .bottle(start: a.clock.now.addingTimeInterval(-300), end: nil, volumeMl: 120, milkType: .formula, notes: nil),
            context: a.context)

        let outcome = await a.sync()

        XCTAssertEqual(outcome, .completed(sent: 2))
        XCTAssertEqual(server.pushLog.count, 1, "um único POST")
        XCTAssertEqual(server.pushLog[0].count, 2, "com as duas mutações, em ordem da fila")
        let queue = await a.store.allMutations()
        XCTAssertTrue(queue.isEmpty)
        for id in [first.id, second.id] {
            let stored = try await a.store.event(id: id)
            XCTAssertEqual(stored?.version, 1)
            XCTAssertEqual(stored?.syncStatus, .synced)
        }
        let bottle = try await a.store.event(id: second.id)
        XCTAssertEqual(bottle?.volumeMl, 120)
        XCTAssertEqual(bottle?.milkType, .formula)
        XCTAssertEqual(server.liveIds.count, 2)
    }

    func testPushBodyUsesDeviceIdAndQueueOrder() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper(minutesAgo: 3)
        _ = try await a.diaper(minutesAgo: 2)
        let expected = await a.store.allMutations().map { $0.mutationId.uuidString.lowercased() }
        await a.sync()
        let request = try XCTUnwrap(StubServer.shared.requests.first { $0.path == "/v1/sync/push" })
        XCTAssertEqual(request.method, "POST")
        XCTAssertEqual(request.bodyJSON?["device_id"] as? String, a.deviceId.uuidString.lowercased())
        XCTAssertEqual(server.pushLog[0], expected)
    }

    func testLostResponseResendsSameMutationAndServerAnswersDuplicate() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        server.dropNextPushResponse = true

        let first = await a.sync()
        XCTAssertEqual(first, .offline, "o servidor aplicou, mas a resposta se perdeu")
        XCTAssertEqual(server.liveIds.count, 1)
        let afterFailure = await a.store.allMutations()
        XCTAssertEqual(afterFailure.count, 1)
        XCTAssertEqual(afterFailure[0].state, .pending)
        XCTAssertEqual(afterFailure[0].attemptCount, 0, "sem rede não há penalidade de backoff")

        let second = await a.sync()
        XCTAssertEqual(second, .completed(sent: 1), "DUPLICATE conta como confirmado")
        XCTAssertEqual(server.liveIds.count, 1, "reenvio nunca duplica")
        XCTAssertEqual(server.pushLog[0], server.pushLog[1], "mesmo mutation_id")
        let remaining = await a.store.allMutations()
        XCTAssertTrue(remaining.isEmpty)
    }

    func testRejectedMutationStaysVisibleAndIsNeverResent() async throws {
        let a = SyncDevice(prefix: "a")
        let event = try await a.diaper()
        server.forced[event.id.uuidString.lowercased()] = FakeSyncServer.Forced(code: "VALIDATION_FAILED", retryable: false, once: false)

        let outcome = await a.sync()
        XCTAssertEqual(outcome, .completed(sent: 0))
        let stored = try await a.store.event(id: event.id)
        XCTAssertEqual(stored?.syncStatus, .rejected)
        let rejected = try await a.store.rejectedMutations(babyId: nil)
        XCTAssertEqual(rejected.count, 1)
        XCTAssertEqual(rejected.first?.lastErrorCode, "VALIDATION_FAILED")

        await a.sync()
        XCTAssertEqual(server.pushLog.count, 1, "recusa definitiva não é reenviada")
    }

    func testTransientBacksOffThenSucceeds() async throws {
        let a = SyncDevice(prefix: "a")
        let event = try await a.diaper()
        server.forced[event.id.uuidString.lowercased()] = FakeSyncServer.Forced(code: "TRANSIENT", retryable: true, once: true)

        await a.sync()
        let queued = await a.store.allMutations()
        XCTAssertEqual(queued[0].state, .pending)
        XCTAssertEqual(queued[0].attemptCount, 1)
        XCTAssertEqual(queued[0].nextAttemptAt, a.clock.now.addingTimeInterval(2))
        let next = await a.engine.nextScheduledAttempt()
        XCTAssertEqual(next, a.clock.now.addingTimeInterval(2), "o coordenador agenda a próxima rodada")

        await a.sync()
        XCTAssertEqual(server.pushLog.count, 1, "ainda em backoff: nada é enviado")

        a.clock.advance(3)
        let outcome = await a.sync()
        XCTAssertEqual(outcome, .completed(sent: 1))
        XCTAssertEqual(server.pushLog.count, 2)
        let remaining = await a.store.allMutations()
        XCTAssertTrue(remaining.isEmpty)
    }

    func testOfflineKeepsEverythingAndDoesNotPenalize() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        server.networkDown = true
        let outcome = await a.sync()
        XCTAssertEqual(outcome, .offline)
        let queued = await a.store.allMutations()
        XCTAssertEqual(queued[0].state, .pending)
        XCTAssertEqual(queued[0].attemptCount, 0)
        XCTAssertNil(queued[0].nextAttemptAt)

        server.networkDown = false
        let back = await a.sync()
        XCTAssertEqual(back, .completed(sent: 1))
    }

    func testPayloadTooLargeSplitsTheBatchUntilItFits() async throws {
        let a = SyncDevice(prefix: "a")
        for minutes in 1...5 { _ = try await a.diaper(minutesAgo: Double(minutes)) }
        server.maxMutationsPerPush = 2

        let outcome = await a.sync()
        XCTAssertEqual(outcome, .completed(sent: 5))
        XCTAssertEqual(server.liveIds.count, 5)
        XCTAssertEqual(server.pushLog.first?.count, 5, "a primeira tentativa levou o lote inteiro")
        let rejected = try await a.store.rejectedMutations(babyId: nil)
        XCTAssertTrue(rejected.isEmpty)
        let queued = await a.store.allMutations()
        XCTAssertTrue(queued.isEmpty)
    }

    func testValidationErrorOnBatchIsolatesTheBadMutation() async throws {
        let a = SyncDevice(prefix: "a")
        let good1 = try await a.diaper(minutesAgo: 3)
        let bad = try await a.diaper(minutesAgo: 2)
        let good2 = try await a.diaper(minutesAgo: 1)
        server.badEntityIds = [bad.id.uuidString.lowercased()]

        let outcome = await a.sync()
        XCTAssertEqual(outcome, .completed(sent: 2))
        let status1 = try await a.store.event(id: good1.id)?.syncStatus
        let status2 = try await a.store.event(id: good2.id)?.syncStatus
        let statusBad = try await a.store.event(id: bad.id)?.syncStatus
        XCTAssertEqual(status1, .synced)
        XCTAssertEqual(status2, .synced)
        XCTAssertEqual(statusBad, .rejected, "só a mutação culpada é recusada, e continua visível")
    }

    // MARK: Conflito e convergência

    func testDisjointFieldsMergeAndLocalEventTakesTheCanonicalEntity() async throws {
        let a = SyncDevice(prefix: "a")
        let event = try await a.diaper()
        await a.sync()
        let seededOptional = try await a.store.event(id: event.id)
        let seeded = try XCTUnwrap(seededOptional)
        // O aparelho B já conhece o evento (versão 1) mas não puxa (sem lista de bebês): o resultado final só
        // pode vir da `entity` canônica devolvida pelo push.
        let b = SyncDevice(prefix: "b", store: InMemoryTrackingStore(events: [seeded]), babyIds: [])

        var typeChange = EventChanges()
        typeChange.diaperType = .dirty
        _ = try await a.repository.update(eventId: event.id, changes: typeChange, context: a.context)
        await a.sync()
        _ = try await b.repository.update(eventId: event.id, changes: notes("b"), context: b.context)

        let outcome = await b.sync()
        XCTAssertEqual(outcome, .completed(sent: 1))
        let merged = try await b.store.event(id: event.id)
        XCTAssertEqual(merged?.version, 3)
        XCTAssertEqual(merged?.diaperType, .dirty, "veio do estado canônico (MERGED)")
        XCTAssertEqual(merged?.notes, "b")
        XCTAssertEqual(merged?.syncStatus, .synced)
        XCTAssertEqual(server.field(event.id, "notes") as? String, "b")
    }

    func testTwoDevicesEditingTheSameFieldConvergeToTheServerOrder() async throws {
        let a = SyncDevice(prefix: "a")
        let b = SyncDevice(prefix: "b")
        let event = try await a.diaper()
        await a.sync()
        await b.sync()
        let known = try await b.store.event(id: event.id)
        XCTAssertEqual(known?.version, 1, "B recebeu o evento de A pelo pull")

        _ = try await a.repository.update(eventId: event.id, changes: notes("de A"), context: a.context)
        _ = try await b.repository.update(eventId: event.id, changes: notes("de B"), context: b.context)
        await a.sync()
        await b.sync()
        await a.sync()

        let finalA = try await a.store.event(id: event.id)
        let finalB = try await b.store.event(id: event.id)
        XCTAssertEqual(finalA?.notes, "de B", "B chegou por último e venceu (ordem do servidor)")
        XCTAssertEqual(finalB?.notes, "de B")
        XCTAssertEqual(finalA?.version, finalB?.version)
        XCTAssertEqual(finalA?.syncStatus, .synced)
        XCTAssertEqual(finalB?.syncStatus, .synced)
        let queueA = await a.store.allMutations()
        let queueB = await b.store.allMutations()
        XCTAssertTrue(queueA.isEmpty && queueB.isEmpty)
    }

    func testTwoDevicesCreateOfflineThenBothSeeEverything() async throws {
        let a = SyncDevice(prefix: "a")
        let b = SyncDevice(prefix: "b")
        let fromA = try await a.diaper(minutesAgo: 5)
        let fromB = try await b.diaper(minutesAgo: 4, type: .dirty)
        await a.sync()
        await b.sync()
        await a.sync()

        for device in [a, b] {
            let ids = try await device.store.events(babyId: baby).map(\.id)
            XCTAssertEqual(Set(ids), [fromA.id, fromB.id])
        }
        XCTAssertEqual(server.liveIds.count, 2)
    }

    // MARK: Pull

    func testPullAppliesSnapshotThenTombstoneInDelta() async throws {
        let a = SyncDevice(prefix: "a")
        let b = SyncDevice(prefix: "b")
        let event = try await a.diaper()
        await a.sync()
        await b.sync()
        let received = try await b.store.event(id: event.id)
        XCTAssertEqual(received?.syncStatus, .synced)
        XCTAssertNil(server.pullLog.last ?? nil, "primeira chamada do B é snapshot (sem cursor)")

        let outcome = try await a.repository.delete(eventId: event.id, context: a.context)
        XCTAssertEqual(outcome, .tombstoned)
        await a.sync()
        await b.sync()

        let afterDelete = try await b.store.event(id: event.id)
        XCTAssertNil(afterDelete, "tombstone do feed remove o registro")
        let visible = try await b.store.events(babyId: baby)
        XCTAssertTrue(visible.isEmpty)
        XCTAssertNotNil(server.pullLog.last ?? nil, "o segundo pull do B usa o cursor")
    }

    func testSnapshotIsPagedUntilHasMoreIsFalse() async throws {
        let a = SyncDevice(prefix: "a")
        let b = SyncDevice(prefix: "b")
        for minutes in 1...5 { _ = try await a.diaper(minutesAgo: Double(minutes)) }
        await a.sync()
        server.pageSize = 2

        let outcome = await b.sync()
        XCTAssertEqual(outcome, .completed(sent: 0))
        let stored = try await b.store.events(babyId: baby)
        XCTAssertEqual(stored.count, 5)
        let pages = Array(server.pullLog.suffix(3))
        XCTAssertNil(pages[0], "a primeira página é o snapshot")
        XCTAssertEqual(pages[1]?.first, "s", "continuação do snapshot pelo cursor devolvido")
        XCTAssertEqual(pages[2]?.first, "s")
        let cursor = try await b.store.syncCursor(babyId: baby)
        XCTAssertEqual(cursor?.first, "c", "o fim do snapshot devolve o cursor de delta")
    }

    func testCursorIsStoredOpaqueAndSentBackUntouched() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        await a.sync()
        let stored = try await a.store.syncCursor(babyId: baby)
        await a.sync()
        let sent = server.pullLog.last ?? nil
        XCTAssertEqual(sent, stored)
    }

    // MARK: 410 (cursor expirado)

    func testExpiredCursorRebuildsSnapshotAndKeepsPendingQueue() async throws {
        let a = SyncDevice(prefix: "a")
        let b = SyncDevice(prefix: "b")
        let stale = try await a.diaper(minutesAgo: 9)
        let kept = try await a.diaper(minutesAgo: 8)
        await a.sync()
        await b.sync()
        // O servidor "esquece" o tombstone de `stale` (retenção vencida): só o snapshot corrige o B.
        server.purge(stale.id)
        server.expireCursors = true
        // B registra algo offline e o envio fica em espera (TRANSIENT): a pendência precisa sobreviver ao resync.
        let pending = try await b.diaper(minutesAgo: 1)
        server.forced[pending.id.uuidString.lowercased()] = FakeSyncServer.Forced(code: "TRANSIENT", retryable: true, once: true)

        let outcome = await b.sync()
        XCTAssertEqual(outcome, .completed(sent: 0))
        let cursors = server.pullLog.suffix(2)
        XCTAssertNotNil(Array(cursors)[0], "primeiro tenta com o cursor guardado")
        XCTAssertNil(Array(cursors)[1], "410 => refaz sem cursor (snapshot)")

        let staleAfter = try await b.store.event(id: stale.id)
        let keptAfter = try await b.store.event(id: kept.id)
        let pendingAfter = try await b.store.event(id: pending.id)
        XCTAssertNil(staleAfter, "o registro que o servidor já não conhece sai")
        XCTAssertNotNil(keptAfter)
        XCTAssertEqual(pendingAfter?.syncStatus, .pending, "a escrita pendente foi preservada")
        let queued = await b.store.allMutations()
        XCTAssertEqual(queued.count, 1)

        b.clock.advance(3)
        let retry = await b.sync()
        XCTAssertEqual(retry, .completed(sent: 1), "e é reenviada depois")
        XCTAssertEqual(server.liveIds.count, 2, "kept + pending (stale foi purgado)")
    }

    // MARK: 403 (acesso revogado)

    func testPushRejectedWithAccessRevokedWipesTheBabyLocally() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        await a.sync()
        _ = try await a.diaper(minutesAgo: 2)
        server.revokedBabies = [baby.uuidString.lowercased()]

        let outcome = await a.sync()
        XCTAssertEqual(outcome, .completed(sent: 0))
        let events = try await a.store.events(babyId: baby)
        let queue = await a.store.allMutations()
        let cursor = try await a.store.syncCursor(babyId: baby)
        XCTAssertTrue(events.isEmpty)
        XCTAssertTrue(queue.isEmpty, "a fila do bebê também é apagada")
        XCTAssertNil(cursor)
        XCTAssertEqual(a.events.all, [.accessRevoked(babyId: baby)], "avisa uma vez só, mesmo com push e pull")
    }

    func testPullForbiddenAccessRevokedWipesTheBabyLocally() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        await a.sync()
        server.revokedBabies = [baby.uuidString.lowercased()]

        await a.sync()
        let events = try await a.store.events(babyId: baby)
        XCTAssertTrue(events.isEmpty)
        XCTAssertEqual(a.events.all, [.accessRevoked(babyId: baby)])
    }

    // MARK: 429

    func testPushRateLimitHonorsRetryAfterAndStopsHammering() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        server.pushScript = [StubResponse(status: 429, json: "{\"code\":\"QUOTA_EXCEEDED\",\"status\":429}",
                                          headers: ["Retry-After": "120"])]

        let first = await a.sync()
        XCTAssertEqual(first, .rateLimited(retryAfter: 120))
        let queued = await a.store.allMutations()
        XCTAssertEqual(queued[0].state, .pending)
        XCTAssertEqual(queued[0].nextAttemptAt, a.clock.now.addingTimeInterval(120), "persistido: sobrevive a reinício")

        let second = await a.sync()
        XCTAssertEqual(second, .rateLimited(retryAfter: 120))
        XCTAssertEqual(server.pushLog.count, 1, "nenhuma requisição enquanto durar o Retry-After")

        a.clock.advance(121)
        let third = await a.sync()
        XCTAssertEqual(third, .completed(sent: 1))
    }

    func testPullRateLimitStopsTheCycle() async throws {
        let a = SyncDevice(prefix: "a")
        server.pullScript = [StubResponse(status: 429, json: "{\"code\":\"RATE_LIMITED\",\"status\":429}",
                                          headers: ["Retry-After": "30"])]
        let outcome = await a.sync()
        XCTAssertEqual(outcome, .rateLimited(retryAfter: 30))
        a.clock.advance(31)
        let later = await a.sync()
        XCTAssertEqual(later, .completed(sent: 0))
    }

    // MARK: Reinício

    func testRestartWithInFlightMutationResendsTheSameMutationIdWithoutDuplicating() async throws {
        let a = SyncDevice(prefix: "a")
        let event = try await a.diaper()
        server.dropNextPushResponse = true
        await a.sync()
        // O processo morreu depois de marcar "em voo" e antes de tratar a resposta.
        let queued = await a.store.allMutations()
        try await a.store.markInFlight(queued.map(\.mutationId))
        let state = await a.store.allMutations().first?.state
        XCTAssertEqual(state, .inFlight)

        let restarted = a.restarted()
        let outcome = await restarted.sync()

        XCTAssertEqual(outcome, .completed(sent: 1))
        XCTAssertEqual(server.pushLog.count, 2)
        XCTAssertEqual(server.pushLog[0], server.pushLog[1])
        XCTAssertEqual(server.liveIds.count, 1)
        let stored = try await a.store.event(id: event.id)
        XCTAssertEqual(stored?.syncStatus, .synced)
        let remaining = await a.store.allMutations()
        XCTAssertTrue(remaining.isEmpty)
    }

    // MARK: Janela de "Desfazer" e rodadas concorrentes

    func testDeleteHeldByUndoWindowIsScheduledNotSent() async throws {
        let store = InMemoryTrackingStore()
        let clock = TestClock()
        let repository = TrackingFixtures.makeRepository(store: store, clock: clock, undoHold: 8)
        let device = SyncDevice(prefix: "a", clock: clock, store: store)
        let event = try await repository.create(.diaper(occurredAt: clock.now.addingTimeInterval(-60), type: .wet, notes: nil),
                                                context: TrackingFixtures.context())
        await device.sync()
        _ = try await repository.delete(eventId: event.id, context: TrackingFixtures.context())

        await device.sync()
        XCTAssertEqual(server.pushLog.count, 1, "o DELETE ainda está na janela de Desfazer")
        let next = await device.engine.nextScheduledAttempt()
        XCTAssertEqual(next, clock.now.addingTimeInterval(8))

        clock.advance(9)
        await device.sync()
        XCTAssertEqual(server.pushLog.count, 2)
        XCTAssertTrue(server.liveIds.isEmpty)
    }

    func testConcurrentSyncCallsShareOneRound() async throws {
        let a = SyncDevice(prefix: "a")
        _ = try await a.diaper()
        async let first = a.sync()
        async let second = a.sync()
        let outcomes = await [first, second]
        XCTAssertTrue(outcomes.allSatisfy { if case .completed = $0 { return true } else { return false } })
        XCTAssertEqual(server.liveIds.count, 1)
        XCTAssertLessThanOrEqual(server.pushLog.count, 1, "o evento nunca é enviado duas vezes")
    }
}
