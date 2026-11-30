import Foundation

public enum SyncOutcome: Equatable, Sendable {
    /// Motor de rede ausente (stub): nada foi enviado nem recebido.
    case notImplemented
    /// Push e pull concluídos. `sent` = mutações que o servidor aplicou (`APPLIED`/`DUPLICATE`) nesta rodada.
    /// Pendências em espera (backoff, `Retry-After`) continuam na fila: ver `SyncEngine.nextScheduledAttempt`.
    case completed(sent: Int)
    case offline
    /// Sem sessão (nunca entrou, ou a sessão foi revogada): nada a fazer até novo login. Não é falha de sync.
    case signedOut
    /// `429`: não tentar de novo antes de `retryAfter` segundos.
    case rateLimited(retryAfter: TimeInterval)
    case failed(UserMessage)
}

/// Fatos que o motor avisa fora do resultado da rodada (a interface decide como mostrar).
public enum SyncEngineEvent: Equatable, Sendable {
    /// O vínculo com o bebê foi revogado (`403 ACCESS_REVOKED` ou mutação rejeitada com esse código): os dados
    /// locais do bebê e a fila dele já foram apagados.
    case accessRevoked(babyId: UUID)
    /// O relógio do aparelho está fora da tolerância do servidor (`CLIENT_CLOCK_SKEW`, UX 4.13).
    case clockSkew(seconds: Int?)
}

/// Motor de sincronização (push/pull). Implementação real: `NetworkSyncEngine`.
public protocol SyncEngine: Sendable {
    /// Uma rodada: envia a fila (`nil` = de todos os bebês) e puxa as mudanças. Chamadas concorrentes se unem.
    func syncNow(babyId: UUID?) async -> SyncOutcome
    /// Próximo horário futuro em que vale rodar de novo (backoff/`Retry-After`/janela de "Desfazer").
    func nextScheduledAttempt() async -> Date?
}

public extension SyncEngine {
    func nextScheduledAttempt() async -> Date? { nil }
}

/// Implementação sem rede, para previews e testes: tudo fica "aguardando envio".
public struct StubSyncEngine: SyncEngine {
    public init() {}
    public func syncNow(babyId: UUID?) async -> SyncOutcome { .notImplemented }
}

/// Indicador de sincronização (UX 4.13): estado único, discreto, nunca modal.
public struct SyncIndicator: Equatable, Sendable {
    public enum Phase: Equatable, Sendable {
        case synced
        case syncing
        case offline
        /// Online com mutações aguardando envio (reenvio automático com backoff).
        case pending
        /// Falha persistente desde `since`.
        case error(since: Date)
    }

    public var phase: Phase
    public var pendingCount: Int
    /// Mutações recusadas em definitivo pelo servidor (precisam de atenção do usuário).
    public var rejectedCount: Int

    public init(phase: Phase, pendingCount: Int, rejectedCount: Int) {
        self.phase = phase
        self.pendingCount = pendingCount
        self.rejectedCount = rejectedCount
    }

    public static func resolve(isOnline: Bool, isSyncing: Bool, failingSince: Date?, pendingCount: Int,
                               rejectedCount: Int) -> SyncIndicator {
        let phase: Phase
        if isSyncing {
            phase = .syncing
        } else if !isOnline {
            phase = .offline
        } else if let failingSince {
            phase = .error(since: failingSince)
        } else if pendingCount > 0 {
            phase = .pending
        } else {
            phase = .synced
        }
        return SyncIndicator(phase: phase, pendingCount: pendingCount, rejectedCount: rejectedCount)
    }
}
