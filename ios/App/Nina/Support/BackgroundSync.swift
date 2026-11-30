import BackgroundTasks
import NinaCore

/// Sync em segundo plano (IOS-003): `BGAppRefreshTask` oportunista. O iOS decide quando (e se) executa; por isso
/// nunca é a única via: o sync também roda depois de escrever, ao abrir o app e ao voltar a rede.
///
/// Requisitos no `Info.plist` (gerado pelo `project.yml`): `BGTaskSchedulerPermittedIdentifiers` com
/// `BackgroundSync.identifier` e `UIBackgroundModes` com `fetch`.
enum BackgroundSync {
    static let identifier = "app.nina.Nina.sync"
    /// Mínimo entre execuções pedido ao sistema (ele pode atrasar mais).
    private static let earliestInterval: TimeInterval = 15 * 60

    /// Chamar uma vez, antes de o app terminar de abrir (`NinaApp.init`).
    @MainActor
    static func register(container: AppContainer) {
        BGTaskScheduler.shared.register(forTaskWithIdentifier: identifier, using: nil) { task in
            guard let refresh = task as? BGAppRefreshTask else {
                task.setTaskCompleted(success: false)
                return
            }
            Task { @MainActor in handle(refresh, container: container) }
        }
    }

    /// Pede a próxima execução. Chamar ao ir para segundo plano.
    static func schedule() {
        let request = BGAppRefreshTaskRequest(identifier: identifier)
        request.earliestBeginDate = Date(timeIntervalSinceNow: earliestInterval)
        // Falha (ex.: simulador, "Atualização em segundo plano" desligada) não é erro do app.
        try? BGTaskScheduler.shared.submit(request)
    }

    @MainActor
    private static func handle(_ task: BGAppRefreshTask, container: AppContainer) {
        schedule()
        let completion = Completion(task: task)
        let work = Task { @MainActor in
            let outcome = await container.syncCoordinator.runOnce()
            switch outcome {
            case .failed, .offline: completion.finish(success: false)
            default: completion.finish(success: true)
            }
        }
        task.expirationHandler = {
            // O que ficou em voo volta à fila na próxima rodada (reenvio idempotente).
            work.cancel()
            completion.finish(success: false)
        }
    }

    /// `setTaskCompleted` só pode ser chamado uma vez (rodada concluída x tempo esgotado).
    private final class Completion: @unchecked Sendable {
        private let task: BGTask
        private let lock = NSLock()
        private var done = false

        init(task: BGTask) { self.task = task }

        func finish(success: Bool) {
            lock.lock()
            let first = !done
            done = true
            lock.unlock()
            if first { task.setTaskCompleted(success: success) }
        }
    }
}
