import SwiftUI
import NinaCore

@main
struct NinaApp: App {
    @State private var container: AppContainer
    @State private var pendingInviteToken: String?
    @AppStorage(ThemePreference.storageKey) private var themeRaw = ThemePreference.system.rawValue
    @Environment(\.scenePhase) private var scenePhase

    init() {
        let container = AppContainer()
        _container = State(initialValue: container)
        // O registro da tarefa de fundo precisa acontecer antes de o app terminar de abrir.
        BackgroundSync.register(container: container)
    }

    private var theme: ThemePreference { ThemePreference(rawValue: themeRaw) ?? .system }

    var body: some Scene {
        WindowGroup {
            RootView(container: container, pendingInviteToken: $pendingInviteToken)
                .tint(Color(.accentPrimary))
                .preferredColorScheme(theme.colorScheme)
                .onChange(of: scenePhase, initial: true) { _, phase in
                    switch phase {
                    case .active: container.syncCoordinator.appBecameActive()
                    case .background: BackgroundSync.schedule()
                    default: break
                    }
                }
                .onOpenURL { url in
                    // nina://invite?token=... (o token só é lido; nunca é registrado em log).
                    if let token = InvitationLink.token(from: url) { pendingInviteToken = token }
                }
        }
    }
}
