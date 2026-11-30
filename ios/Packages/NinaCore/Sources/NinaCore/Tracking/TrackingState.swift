import Foundation

/// Resultado de excluir um evento localmente.
public enum DeleteOutcome: Equatable, Sendable {
    /// A criação nunca saiu do aparelho: nada foi ao servidor, o registro e suas mutações foram descartados.
    case discarded
    /// Tombstone local + mutação `DELETE` na fila (o registro some das telas; a linha é removida na confirmação).
    case tombstoned
    case notFound
}

/// Resultado de uma mutação no push, já reduzido ao que a fila precisa. A decodificação do contrato fica em
/// `PushResponse`; a rede (Onda 5) só traduz uma coisa na outra.
public struct PushItemResult: Equatable, Sendable {
    public var mutationId: UUID
    public var status: PushStatus
    public var version: Int?
    public var retryable: Bool?
    public var problemCode: String?
    public var retryAfter: TimeInterval?
    /// Resolução de conflito devolvida pelo servidor (`NONE`, `MERGED`, `DELETE_WINS`...).
    public var resolution: SyncResolution?
    /// Estado canônico do servidor (presente em `DUPLICATE` e quando `resolution != NONE`): o cliente reconcilia
    /// sem novo pull, desde que a entidade não tenha mais mutações locais na fila.
    public var entity: TrackedEvent?

    public init(mutationId: UUID, status: PushStatus, version: Int? = nil, retryable: Bool? = nil,
                problemCode: String? = nil, retryAfter: TimeInterval? = nil, resolution: SyncResolution? = nil,
                entity: TrackedEvent? = nil) {
        self.mutationId = mutationId
        self.status = status
        self.version = version
        self.retryable = retryable
        self.problemCode = problemCode
        self.retryAfter = retryAfter
        self.resolution = resolution
        self.entity = entity
    }
}

/// Uma mudança do feed de `GET /sync/pull` já traduzida para o modelo local. `event == nil` é tombstone.
/// Entidades fora do tracking (`BABY`, `SLEEP_PREFERENCES`, `SLEEP_PREDICTION`) nem chegam aqui.
public struct PulledChange: Equatable, Sendable {
    public var entityId: UUID
    public var version: Int
    public var event: TrackedEvent?

    public init(entityId: UUID, version: Int, event: TrackedEvent?) {
        self.entityId = entityId
        self.version = version
        self.event = event
    }

    public var isTombstone: Bool { event == nil }
}

/// Estado de tracking (eventos tocados + fila) com todas as operações compostas e atômicas do offline-first.
/// É código puro e síncrono: a mesma lógica serve ao `InMemoryTrackingStore` (testes) e ao SwiftData (app),
/// que carrega só as linhas necessárias, aplica a operação e persiste a diferença (`changes(from:)`).
public struct TrackingState: Sendable {
    public var events: [UUID: TrackedEvent]
    public var queue: MutationQueueState

    public init(events: [UUID: TrackedEvent] = [:], queue: MutationQueueState = MutationQueueState()) {
        self.events = events
        self.queue = queue
    }

    // MARK: Escrita local (um evento + sua mutação, atomicamente)

    public mutating func create(_ event: TrackedEvent, mutation: QueuedMutation) {
        // Reenvio da mesma criação (mesmo mutation_id) não duplica nada.
        guard queue.enqueue(mutation) else { return }
        events[event.id] = event
    }

    public mutating func update(_ event: TrackedEvent, mutation: QueuedMutation) {
        guard queue.enqueue(mutation) else { return }
        events[event.id] = event
    }

    public mutating func delete(eventId: UUID, at date: Date, mutation: QueuedMutation) -> DeleteOutcome {
        guard var event = events[eventId] else { return .notFound }
        let create = queue.mutations(forEntity: eventId).first { $0.op == .create }
        if queue.discardUnsentEntity(eventId) || (create?.state == .rejected && event.version == 0) {
            queue.removeAll(forEntity: eventId)
            removeEventAndWakes(eventId)
            return .discarded
        }
        guard queue.enqueue(mutation) else { return .tombstoned }
        event.deletedAt = date
        event.syncStatus = .pending
        events[eventId] = event
        if event.kind == .sleep {
            // O servidor apaga os despertares em cascata; localmente eles somem junto e voltam se houver "Desfazer".
            for id in wakeIds(of: eventId) {
                events[id]?.deletedAt = date
            }
        }
        return .tombstoned
    }

    /// "Desfazer" exclusão: só vale enquanto o `DELETE` não foi enviado.
    public mutating func undoDelete(eventId: UUID) -> Bool {
        guard var event = events[eventId], event.deletedAt != nil, queue.cancelPendingDelete(forEntity: eventId) else {
            return false
        }
        event.deletedAt = nil
        event.syncStatus = queue.unconfirmedCount(forEntity: eventId) == 0 ? .synced : .pending
        events[eventId] = event
        if event.kind == .sleep {
            for id in wakeIds(of: eventId) { events[id]?.deletedAt = nil }
        }
        return true
    }

    // MARK: Resultado do push

    public mutating func apply(_ result: PushItemResult, now: Date, policy: RetryPolicy = RetryPolicy()) {
        guard let mutation = queue.mutation(result.mutationId) else { return }
        switch result.status {
        case .applied, .duplicate:
            confirm(mutation, version: result.version)
            reconcile(canonical: result.entity, resolution: result.resolution, mutation: mutation)
        case .rejected:
            let code = result.problemCode
            // Já excluído no servidor: o resultado desejado (sumir) já aconteceu. Idempotente.
            if code == "ENTITY_DELETED" || (code == "ENTITY_NOT_FOUND" && mutation.op == .delete) {
                queue.markApplied(mutation.mutationId, serverVersion: nil)
                queue.removeAll(forEntity: mutation.entityId)
                removeEventAndWakes(mutation.entityId)
            } else if result.retryable == true {
                queue.markFailed(mutation.mutationId, retryable: true, code: code, now: now, policy: policy,
                                 retryAfter: result.retryAfter)
            } else {
                // `retryable` ausente em REJECTED é tratado como definitivo: nunca se descarta em silêncio.
                queue.markFailed(mutation.mutationId, retryable: false, code: code, now: now, policy: policy)
                events[mutation.entityId]?.syncStatus = .rejected
            }
        case .unknown:
            // Status futuro: não presumimos sucesso. Volta para a fila com backoff.
            queue.markFailed(mutation.mutationId, retryable: true, code: "UNKNOWN_STATUS", now: now, policy: policy)
        }
    }

    private mutating func confirm(_ mutation: QueuedMutation, version: Int?) {
        queue.markApplied(mutation.mutationId, serverVersion: version)
        let entityId = mutation.entityId
        if mutation.op == .delete {
            queue.removeAll(forEntity: entityId)
            removeEventAndWakes(entityId)
            return
        }
        guard var event = events[entityId] else { return }
        if let version { event.version = max(event.version, version) }
        if event.deletedAt == nil {
            event.syncStatus = queue.unconfirmedCount(forEntity: entityId) == 0 ? .synced : .pending
        }
        events[entityId] = event
    }

    /// Aplica o estado canônico devolvido junto com `APPLIED`/`DUPLICATE` (conflito resolvido pelo servidor).
    /// Só quando a entidade não tem mais mutações locais: senão a intenção local ainda não enviada prevalece
    /// e a próxima resposta/pull a reconcilia.
    private mutating func reconcile(canonical: TrackedEvent?, resolution: SyncResolution?, mutation: QueuedMutation) {
        guard mutation.op != .delete else { return }
        let entityId = mutation.entityId
        guard queue.unconfirmedCount(forEntity: entityId) == 0 else { return }
        if resolution == .deleteWins {
            // Exclusão concorrente de outro aparelho prevaleceu (D-36): o registro some aqui também.
            queue.removeAll(forEntity: entityId)
            removeEventAndWakes(entityId)
            return
        }
        guard let canonical, let local = events[entityId], canonical.version >= local.version else { return }
        var merged = canonical
        merged.syncStatus = .synced
        merged.deletedAt = nil
        if merged.kind == .wake { merged.tz = local.tz }
        events[entityId] = merged
    }

    // MARK: Resultado do pull

    /// Aplica uma mudança do feed de pull. Idempotente e ordenada por `version` por entidade (ADR-0003).
    /// Mutação local ainda na fila vence o conteúdo recebido (a intenção do usuário não é sobrescrita; o push a
    /// reconcilia). Tombstone remove o registro, salvo se há mutação ativa (o push responde `ENTITY_DELETED`).
    public mutating func applyPulled(_ change: PulledChange) {
        let id = change.entityId
        guard let incoming = change.event else {
            applyTombstone(id)
            return
        }
        let hasMutations = !queue.mutations(forEntity: id).isEmpty
        if let local = events[id] {
            guard !hasMutations, local.version <= change.version else { return }
            var merged = incoming
            merged.syncStatus = .synced
            merged.deletedAt = nil
            // O despertar do contrato não traz `tz`: mantém o local.
            if merged.kind == .wake { merged.tz = local.tz }
            events[id] = merged
        } else {
            guard !hasMutations else { return }
            var merged = incoming
            merged.syncStatus = .synced
            merged.deletedAt = nil
            events[id] = merged
        }
    }

    private mutating func applyTombstone(_ id: UUID) {
        let hasActiveMutation = queue.mutations(forEntity: id).contains { $0.state != .rejected }
        guard !hasActiveMutation else { return }
        queue.removeAll(forEntity: id)
        removeEventAndWakes(id)
    }

    /// Descarta uma mutação recusada (e as dependentes). Criação nunca aceita some junto com o registro.
    public mutating func discardRejected(mutationId: UUID) {
        guard let mutation = queue.mutation(mutationId), mutation.state == .rejected else { return }
        let entityId = mutation.entityId
        queue.removeAll(forEntity: entityId)
        guard var event = events[entityId] else { return }
        if event.version == 0 {
            removeEventAndWakes(entityId)
        } else {
            // Edição/exclusão recusada: o conteúdo local pode divergir do servidor até o próximo pull (Onda 5
            // deve rebuscar a entidade). Exclusão recusada devolve o registro à tela.
            event.deletedAt = nil
            event.syncStatus = .synced
            events[entityId] = event
        }
    }

    // MARK: Auxiliares

    private func wakeIds(of sleepId: UUID) -> [UUID] {
        events.values.filter { $0.kind == .wake && $0.sleepSessionId == sleepId }.map(\.id)
    }

    private mutating func removeEventAndWakes(_ id: UUID) {
        if events[id]?.kind == .sleep {
            for wake in wakeIds(of: id) {
                queue.removeAll(forEntity: wake)
                events[wake] = nil
            }
        }
        events[id] = nil
    }

    /// Diferença entre o estado antes e depois, para persistências que gravam só o que mudou.
    public func changes(from before: TrackingState) -> (upsertEvents: [TrackedEvent], removedEventIds: [UUID],
                                                         upsertMutations: [QueuedMutation], removedMutationIds: [UUID]) {
        let upserts = events.values.filter { before.events[$0.id] != $0 }
        let removedEvents = before.events.keys.filter { events[$0] == nil }
        let beforeMutations = Dictionary(uniqueKeysWithValues: before.queue.mutations.map { ($0.mutationId, $0) })
        let afterIds = Set(queue.mutations.map(\.mutationId))
        let upsertMutations = queue.mutations.filter { beforeMutations[$0.mutationId] != $0 }
        let removedMutations = beforeMutations.keys.filter { !afterIds.contains($0) }
        return (Array(upserts), Array(removedEvents), upsertMutations, Array(removedMutations))
    }
}
