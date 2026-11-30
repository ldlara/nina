import Foundation
import Observation

/// Gatilhos do sync (IOS-003): depois de escrever, ao abrir/voltar ao app, quando a rede volta e em segundo
/// plano (a ponte com `BGTaskScheduler` fica no app). Também agenda a próxima rodada quando há espera
/// (backoff, `Retry-After`, janela de "Desfazer") e guarda o estado que o indicador de sync mostra.
///
/// Nunca bloqueia o registro: toda chamada é "dispare e esqueça"; a escrita já está no banco local.
@Observable
@MainActor
public final class SyncCoordinator {
    /// Há uma rodada em andamento.
    public private(set) var isSyncing = false
    /// Falha persistente desde este instante (alimenta o estado "erro" do indicador).
    public private(set) var failingSince: Date?
    /// Sobe a cada rodada concluída: a interface recarrega as listas quando muda.
    public private(set) var completionCount = 0
    /// O relógio do aparelho passou da tolerância do servidor (`CLIENT_CLOCK_SKEW`).
    public private(set) var clockSkewDetected = false

    @ObservationIgnored private let engine: SyncEngine
    @ObservationIgnored private let store: TrackingStore
    @ObservationIgnored private let now: NowProvider
    @ObservationIgnored private let sleep: @Sendable (TimeInterval) async throws -> Void
    @ObservationIgnored private let policy: RetryPolicy
    /// O motor já apagou os dados locais do bebê; a interface atualiza a lista de bebês.
    @ObservationIgnored public var onAccessRevoked: @MainActor (UUID) -> Void
    @ObservationIgnored private var loop: Task<Void, Never>?
    @ObservationIgnored private var again = false
    @ObservationIgnored private var retryTask: Task<Void, Never>?
    @ObservationIgnored private var retryAt: Date?
    @ObservationIgnored private var consecutiveFailures = 0

    public init(engine: SyncEngine, store: TrackingStore, now: @escaping NowProvider = NinaClock.system,
                policy: RetryPolicy = RetryPolicy(),
                sleep: @escaping @Sendable (TimeInterval) async throws -> Void = { seconds in
                    try await Task.sleep(nanoseconds: UInt64(max(0, seconds) * 1_000_000_000))
                },
                onAccessRevoked: @escaping @MainActor (UUID) -> Void = { _ in }) {
        self.engine = engine
        self.store = store
        self.now = now
        self.policy = policy
        self.sleep = sleep
        self.onAccessRevoked = onAccessRevoked
    }

    // MARK: Gatilhos

    /// Depois de uma escrita local e ao abrir o app. Várias chamadas seguidas viram uma rodada (mais uma, se
    /// chegaram durante a rodada).
    public func requestSync() {
        if loop != nil {
            again = true
            return
        }
        loop = Task { [weak self] in await self?.drain() }
    }

    /// A tela voltou ao primeiro plano.
    public func appBecameActive() { requestSync() }

    /// `NWPathMonitor`: rede voltou. Zera as esperas de backoff (a espera era por falta de rede) e sincroniza.
    public func networkChanged(isOnline: Bool) {
        guard isOnline else { return }
        Task { [weak self] in
            guard let self else { return }
            try? await self.store.retryNow(babyId: nil)
            self.requestSync()
        }
    }

    /// "Tentar agora": zera backoff, sincroniza e espera terminar (devolve o resultado para a interface).
    @discardableResult
    public func retryNow() async -> SyncOutcome {
        try? await store.retryNow(babyId: nil)
        return await runOnce()
    }

    /// Uma rodada avulsa e aguardada (tarefa em segundo plano). Une-se a uma rodada em andamento no motor.
    @discardableResult
    public func runOnce() async -> SyncOutcome {
        isSyncing = true
        let outcome = await engine.syncNow(babyId: nil)
        isSyncing = false
        await handle(outcome)
        return outcome
    }

    /// Eventos do motor (acesso revogado, relógio).
    public func handle(_ event: SyncEngineEvent) {
        switch event {
        case .accessRevoked(let babyId): onAccessRevoked(babyId)
        case .clockSkew: clockSkewDetected = true
        }
    }

    public func dismissClockSkew() { clockSkewDetected = false }

    // MARK: Interno

    private func drain() async {
        repeat {
            again = false
            _ = await runOnce()
        } while again
        loop = nil
    }

    private func handle(_ outcome: SyncOutcome) async {
        switch outcome {
        case .completed:
            consecutiveFailures = 0
            failingSince = nil
            completionCount += 1
            // Pendências em espera (TRANSIENT, `Retry-After`, "Desfazer") acordam a rodada seguinte.
            if let next = await engine.nextScheduledAttempt() { schedule(at: next) }
        case .rateLimited(let retryAfter):
            schedule(at: now().addingTimeInterval(retryAfter))
        case .offline, .failed:
            if case .failed = outcome, failingSince == nil { failingSince = now() }
            consecutiveFailures += 1
            // A volta da rede dispara `networkChanged`; este alarme cobre o caso de a rede "voltar" sem aviso.
            schedule(at: now().addingTimeInterval(policy.delay(afterFailures: consecutiveFailures)))
        case .signedOut, .notImplemented:
            break
        }
    }

    /// Mantém no máximo um alarme: o mais próximo no futuro.
    private func schedule(at date: Date) {
        let delay = max(1, date.timeIntervalSince(now()))
        let target = now().addingTimeInterval(delay)
        if let retryAt, retryAt <= target, retryTask != nil { return }
        retryTask?.cancel()
        retryAt = target
        let wait = sleep
        retryTask = Task { [weak self] in
            do { try await wait(delay) } catch { return }
            await self?.alarmFired()
        }
    }

    private func alarmFired() {
        retryTask = nil
        retryAt = nil
        requestSync()
    }
}

/// Adaptador: entrega o `SyncCoordinator` (main actor) aos ViewModels como um `SyncEngine`. A rodada passa pelo
/// coordenador, que atualiza o indicador e agenda a próxima tentativa.
public struct CoordinatedSyncEngine: SyncEngine {
    private let coordinator: SyncCoordinator

    public init(coordinator: SyncCoordinator) { self.coordinator = coordinator }

    public func syncNow(babyId: UUID?) async -> SyncOutcome { await coordinator.runOnce() }
}
