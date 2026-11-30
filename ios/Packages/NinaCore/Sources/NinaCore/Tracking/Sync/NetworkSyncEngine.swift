import Foundation

/// Motor de sincronização de rede (IOS-003; ADR-0003, ADR-0009; contrato v1.0.1 `/sync/push` e `/sync/pull`).
///
/// Uma rodada = **push** (fila em ordem, em lotes) + **pull** por cursor opaco de cada bebê. Garantias:
/// - Reenvio nunca duplica: o `mutation_id` é a chave de idempotência e nunca é regenerado; o servidor responde
///   `DUPLICATE` e a fila é limpa do mesmo jeito que em `APPLIED`.
/// - Nada se perde: mutação só sai da fila quando o servidor confirma (`APPLIED`/`DUPLICATE`) ou a recusa é
///   definitiva (fica visível como `rejected`). Falha de rede/5xx/`TRANSIENT`/`429` voltam a `pending` com backoff.
/// - Uma rodada por vez (single-flight): chamadas concorrentes se unem à rodada em andamento e, se pediram algo
///   a mais (outro bebê), rodam mais uma em seguida.
/// - O estado de espera por `429` fica na fila (`nextAttemptAt`) e em memória (`blockedUntil`): nada de laço apertado.
public actor NetworkSyncEngine: SyncEngine {
    /// Lotes de até 50 (recomendação do spike ARCH-003; o contrato aceita 100).
    public static let maxBatchSize = 50
    /// `limits.sync_max_payload_bytes` padrão (256 KiB).
    static let maxPayloadBytes = 262_144
    static let maxBatchesPerCycle = 200
    static let maxPagesPerBaby = 1_000
    static let pageSize = 200
    /// Recusas por `400` na mesma rodada antes de desconfiar de erro sistêmico (e não da mutação).
    static let maxInvalidRejectionsPerCycle = 3

    private enum Scope: Equatable {
        case all
        case baby(UUID)

        var babyId: UUID? {
            if case .baby(let id) = self { return id }
            return nil
        }

        func merged(with other: Scope) -> Scope { self == other ? self : .all }
    }

    /// Interrompe a rodada atual.
    private enum Stop: Error {
        case offline
        case signedOut
        case rateLimited(TimeInterval)
        case failed(UserMessage)
    }

    /// Classificação de um erro de rede/HTTP.
    private enum Failure {
        case offline
        case signedOut
        case rateLimited(TimeInterval)
        case payloadTooLarge
        case invalidRequest(String)
        case cancelled
        case server(UserMessage)
    }

    private enum PullRecovery {
        case resync
        case skip
    }

    private struct Report {
        var sent = 0
        var invalidRejections = 0
        /// Bebês cujo acesso foi revogado nesta rodada (o aviso sai uma vez só).
        var revoked: Set<UUID> = []
    }

    private let client: APIClientProtocol
    private let store: TrackingStore
    private let deviceId: UUID
    private let babyIds: @Sendable () async -> [UUID]
    private let now: NowProvider
    private let policy: RetryPolicy
    private let onEvent: @Sendable (SyncEngineEvent) -> Void

    private var batchSize = NetworkSyncEngine.maxBatchSize
    private var running: Task<SyncOutcome, Never>?
    private var queued: Scope?
    private var recovered = false
    private var blockedUntil: Date?

    /// - Parameter babyIds: bebês cujo feed é puxado quando a rodada não é de um bebê específico.
    public init(client: APIClientProtocol, store: TrackingStore, deviceId: UUID,
                babyIds: @escaping @Sendable () async -> [UUID],
                now: @escaping NowProvider = NinaClock.system, policy: RetryPolicy = RetryPolicy(),
                onEvent: @escaping @Sendable (SyncEngineEvent) -> Void = { _ in }) {
        self.client = client
        self.store = store
        self.deviceId = deviceId
        self.babyIds = babyIds
        self.now = now
        self.policy = policy
        self.onEvent = onEvent
    }

    // MARK: SyncEngine

    public func syncNow(babyId: UUID?) async -> SyncOutcome {
        let scope: Scope = babyId.map { Scope.baby($0) } ?? .all
        if let running {
            queued = queued.map { $0.merged(with: scope) } ?? scope
            return await running.value
        }
        let task = Task { await self.runLoop(first: scope) }
        running = task
        return await task.value
    }

    public func nextScheduledAttempt() async -> Date? {
        var dates: [Date] = []
        if let next = try? await store.nextAttemptDate(babyId: nil) { dates.append(next) }
        if let until = blockedUntil { dates.append(until) }
        let current = now()
        return dates.filter { $0 > current }.min()
    }

    // MARK: Rodadas

    private func runLoop(first: Scope) async -> SyncOutcome {
        var scope = first
        var outcome: SyncOutcome = .completed(sent: 0)
        while true {
            outcome = await runCycle(scope: scope)
            guard case .completed = outcome, let next = queued else { break }
            queued = nil
            scope = next
        }
        queued = nil
        running = nil
        return outcome
    }

    private func runCycle(scope: Scope) async -> SyncOutcome {
        if !recovered {
            // Reinício do app: o que ficou "em voo" volta a `pending` sem penalidade (reenvio é idempotente).
            recovered = true
            try? await store.recoverInFlight()
        }
        if let until = blockedUntil {
            let remaining = until.timeIntervalSince(now())
            if remaining > 0 { return .rateLimited(retryAfter: remaining) }
            blockedUntil = nil
        }
        var report = Report()
        do {
            try await pushPhase(scope: scope, report: &report)
            try await pullPhase(scope: scope, report: &report)
        } catch let stop as Stop {
            return Self.outcome(for: stop)
        } catch {
            return .failed(.generic)
        }
        return .completed(sent: report.sent)
    }

    private static func outcome(for stop: Stop) -> SyncOutcome {
        switch stop {
        case .offline: return .offline
        case .signedOut: return .signedOut
        case .rateLimited(let seconds): return .rateLimited(retryAfter: seconds)
        case .failed(let message): return .failed(message)
        }
    }

    // MARK: Push

    private func pushPhase(scope: Scope, report: inout Report) async throws {
        for _ in 0..<Self.maxBatchesPerCycle {
            let batch = try await store.nextBatch(now: now(), limit: batchSize, babyId: scope.babyId)
            if batch.isEmpty { return }
            let clean = try await push(batch, report: &report)
            // Falha transitória: parar de insistir nesta rodada (o backoff já foi gravado na fila).
            if !clean { return }
        }
    }

    /// Envia um lote. Devolve `true` se houve progresso limpo (pode haver outro lote); `false` se alguma
    /// mutação voltou para a fila com backoff.
    private func push(_ original: [QueuedMutation], report: inout Report) async throws -> Bool {
        var batch = original
        var body = try SyncWire.pushBody(deviceId: deviceId, mutations: batch)
        while body.count > Self.maxPayloadBytes && batch.count > 1 {
            batch = Array(batch.prefix(max(1, batch.count / 2)))
            batchSize = batch.count
            body = try SyncWire.pushBody(deviceId: deviceId, mutations: batch)
        }
        try await store.markInFlight(batch.map(\.mutationId))
        let response: PushResponse
        do {
            let endpoint = Endpoint(method: .post, path: "/sync/push", body: body)
            response = try await client.send(endpoint, as: PushResponse.self)
        } catch {
            return try await handlePushFailure(error, batch: batch, report: &report)
        }
        return try await applyPush(response, batch: batch, report: &report)
    }

    private func applyPush(_ response: PushResponse, batch: [QueuedMutation], report: inout Report) async throws -> Bool {
        try await store.apply(response.results.map { $0.itemResult() }, now: now(), policy: policy)
        let answered = Set(response.results.map(\.mutationId))
        let missing = batch.contains { !answered.contains($0.mutationId) }
        if missing {
            // O servidor não respondeu todas: o que sobrou "em voo" volta com backoff.
            try await store.releaseInFlight(now: now(), policy: policy, retryAfter: nil)
        }
        batchSize = min(Self.maxBatchSize, batchSize * 2)

        let babyOf = Dictionary(batch.map { ($0.mutationId, $0.babyId) }, uniquingKeysWith: { first, _ in first })
        var clean = !missing
        var revoked: [UUID] = []
        var skew: PushWarning?
        for result in response.results {
            switch result.status {
            case .applied, .duplicate:
                report.sent += 1
            case .rejected:
                if result.retryable == true { clean = false }
                if result.problem?.code == ProblemCode.accessRevoked, let baby = babyOf[result.mutationId],
                   !revoked.contains(baby) {
                    revoked.append(baby)
                }
            case .unknown:
                clean = false
            }
            if skew == nil { skew = result.warnings?.first { $0.code == "CLIENT_CLOCK_SKEW" } }
        }
        for baby in revoked { try await revoke(baby, report: &report) }
        if let skew { onEvent(.clockSkew(seconds: skew.skewSeconds)) }
        return clean
    }

    private func handlePushFailure(_ error: Error, batch: [QueuedMutation], report: inout Report) async throws -> Bool {
        switch Self.classify(error) {
        case .offline:
            try? await store.recoverInFlight()
            throw Stop.offline
        case .signedOut:
            try? await store.recoverInFlight()
            throw Stop.signedOut
        case .cancelled:
            try? await store.recoverInFlight()
            throw Stop.failed(.generic)
        case .rateLimited(let seconds):
            let wait = block(for: seconds)
            let longer = RetryPolicy(baseDelay: policy.baseDelay, multiplier: policy.multiplier,
                                     maxDelay: max(policy.maxDelay, wait), jitter: policy.jitter)
            try? await store.releaseInFlight(now: now(), policy: longer, retryAfter: wait)
            throw Stop.rateLimited(wait)
        case .payloadTooLarge:
            return try await splitOrReject(batch, code: ProblemCode.payloadTooLarge, report: &report, systemic: false)
        case .invalidRequest(let code):
            return try await splitOrReject(batch, code: code, report: &report, systemic: true)
        case .server(let message):
            try? await store.releaseInFlight(now: now(), policy: policy, retryAfter: nil)
            throw Stop.failed(message)
        }
    }

    /// `413`/`400` do lote inteiro: divide ao meio até isolar a mutação culpada; uma mutação sozinha recusada
    /// pelo servidor vira `rejected` (definitiva, visível ao usuário; nunca some em silêncio).
    private func splitOrReject(_ batch: [QueuedMutation], code: String, report: inout Report,
                               systemic: Bool) async throws -> Bool {
        try await store.recoverInFlight()
        if batch.count > 1 {
            batchSize = max(1, batch.count / 2)
            return true
        }
        if systemic {
            report.invalidRejections += 1
            // Várias mutações seguidas "inválidas" sugerem problema do pedido (ex.: dispositivo), não dos dados.
            if report.invalidRejections > Self.maxInvalidRejectionsPerCycle { throw Stop.failed(.generic) }
        }
        let rejection = PushItemResult(mutationId: batch[0].mutationId, status: .rejected, retryable: false,
                                       problemCode: code)
        try await store.apply([rejection], now: now(), policy: policy)
        return true
    }

    // MARK: Pull

    private func pullPhase(scope: Scope, report: inout Report) async throws {
        let ids: [UUID]
        switch scope {
        case .baby(let id): ids = [id]
        case .all: ids = await babyIds()
        }
        for baby in ids { try await pull(baby: baby, report: &report) }
    }

    /// Páginas até `has_more=false`. O cursor só é gravado junto com as mudanças da página (`applyPulled`).
    private func pull(baby: UUID, report: inout Report) async throws {
        var resynced = false
        for _ in 0..<Self.maxPagesPerBaby {
            let cursor = try await store.syncCursor(babyId: baby)
            var query = [URLQueryItem(name: "baby_id", value: baby.uuidString.lowercased()),
                         URLQueryItem(name: "limit", value: String(Self.pageSize))]
            if let cursor { query.append(URLQueryItem(name: "cursor", value: cursor)) }
            let response: PullResponse
            do {
                response = try await client.send(Endpoint(method: .get, path: "/sync/pull", query: query),
                                                 as: PullResponse.self)
            } catch {
                switch try await handlePullFailure(error, baby: baby, alreadyResynced: resynced, report: &report) {
                case .resync:
                    resynced = true
                    continue
                case .skip:
                    return
                }
            }
            try await store.applyPulled(response.changes.compactMap(\.pulledChange), babyId: baby,
                                        cursor: response.nextCursor)
            if !response.hasMore { return }
            // `has_more` com página vazia e o mesmo cursor: sem progresso, não fica em laço.
            if response.changes.isEmpty && response.nextCursor == cursor { return }
        }
    }

    private func handlePullFailure(_ error: Error, baby: UUID, alreadyResynced: Bool,
                                   report: inout Report) async throws -> PullRecovery {
        if let api = error as? APIError, case .problem(let problem, let status) = api {
            if status == 410 || problem.code == ProblemCode.syncCursorExpired {
                // Cursor expirado (> 90 dias) ou inválido: refaz o snapshot sem perder as pendências.
                if alreadyResynced { throw Stop.failed(.generic) }
                try await store.resetSyncedState(babyId: baby)
                return .resync
            }
            if status == 403 && problem.code == ProblemCode.accessRevoked {
                try await revoke(baby, report: &report)
                return .skip
            }
            // Bebê inexistente para este usuário: nada a puxar (nada é apagado sem `ACCESS_REVOKED`).
            if status == 404 { return .skip }
        }
        switch Self.classify(error) {
        case .offline: throw Stop.offline
        case .signedOut: throw Stop.signedOut
        case .rateLimited(let seconds): throw Stop.rateLimited(block(for: seconds))
        case .cancelled: throw Stop.failed(.generic)
        case .payloadTooLarge, .invalidRequest: throw Stop.failed(.generic)
        case .server(let message): throw Stop.failed(message)
        }
    }

    // MARK: Auxiliares

    /// Acesso revogado: apaga eventos, fila e cursor do bebê neste aparelho e avisa a interface.
    private func revoke(_ baby: UUID, report: inout Report) async throws {
        guard report.revoked.insert(baby).inserted else { return }
        try await store.clear(babyId: baby)
        onEvent(.accessRevoked(babyId: baby))
    }

    /// Registra a espera imposta pelo servidor (`Retry-After`, 1 s a 24 h) e devolve o valor aplicado.
    private func block(for seconds: TimeInterval) -> TimeInterval {
        let wait = min(max(seconds, 1), 86_400)
        blockedUntil = now().addingTimeInterval(wait)
        return wait
    }

    private static func classify(_ error: Error) -> Failure {
        if error is CancellationError { return .cancelled }
        guard let api = error as? APIError else { return .server(.generic) }
        switch api {
        case .network(let urlError):
            return isOffline(urlError) ? .offline : .server(.offline)
        case .notAuthenticated:
            return .signedOut
        case .problem(let problem, let status):
            switch status {
            case 429: return .rateLimited(TimeInterval(problem.retryAfterSeconds ?? 60))
            case 413: return .payloadTooLarge
            case 400: return .invalidRequest(problem.code)
            case 401: return .signedOut
            default: return .server(.generic)
            }
        case .unexpectedStatus(let status):
            return status == 413 ? .payloadTooLarge : .server(.generic)
        case .decoding, .invalidRequest:
            return .server(.generic)
        }
    }

    private static func isOffline(_ error: URLError) -> Bool {
        switch error.code {
        case .notConnectedToInternet, .networkConnectionLost, .dataNotAllowed, .internationalRoamingOff,
             .cannotConnectToHost, .cannotFindHost, .dnsLookupFailed:
            return true
        default:
            return false
        }
    }
}
