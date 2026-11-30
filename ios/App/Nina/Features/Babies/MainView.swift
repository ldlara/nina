import SwiftUI
import NinaCore

@MainActor
struct MainView: View {
    let container: AppContainer
    @Bindable private var babies: BabiesViewModel
    @Binding var pendingInviteToken: String?

    init(container: AppContainer, pendingInviteToken: Binding<String?>) {
        self.container = container
        self.babies = container.babies
        self._pendingInviteToken = pendingInviteToken
    }

    var body: some View {
        content
            .task {
                await babies.load()
                container.syncCoordinator.requestSync()
            }
            // Bebê novo na lista (login, convite aceito): puxa o snapshot dele.
            .onChange(of: babies.babies.map(\.id)) { _, _ in container.syncCoordinator.requestSync() }
            .sheet(isPresented: Binding(get: { pendingInviteToken != nil },
                                        set: { if !$0 { pendingInviteToken = nil } })) {
                InvitationAcceptScreen(container: container, token: pendingInviteToken ?? "")
            }
    }

    @ViewBuilder private var content: some View {
        if babies.needsFirstBaby {
            NavigationStack {
                BabyFormScreen(container: container, mode: .create, onSaved: { babies.didSave($0) })
                    .navigationTitle(Text("baby.create.title"))
                    .navigationBarTitleDisplayMode(.inline)
            }
        } else if babies.babies.isEmpty {
            LoadingOrErrorView(state: babies.state, retry: { Task { await babies.load() } })
        } else {
            if let baby = babies.selectedBaby {
                // Hoje e Linha do tempo compartilham o mesmo ViewModel de tracking do bebê selecionado.
                let tracking = container.trackingViewModel(for: baby)
                TabView {
                    HomeView(container: container, babies: babies, tracking: tracking)
                        .tabItem { Label("tab.home", systemImage: "moon.stars") }
                    TimelineScreen(container: container, tracking: tracking)
                        .tabItem { Label("tab.timeline", systemImage: "list.bullet.rectangle") }
                    MoreView(container: container, babies: babies, tracking: tracking, pendingInviteToken: $pendingInviteToken)
                        .tabItem { Label("tab.more", systemImage: "ellipsis.circle") }
                }
                .task(id: tracking.context) { await tracking.reload() }
                .onChange(of: container.network.isOnline, initial: true) { _, online in tracking.isOnline = online }
                // Indicador, recarga e avisos do sync que roda fora do ViewModel (abrir o app, rede, segundo plano).
                .onChange(of: container.syncCoordinator.isSyncing, initial: true) { _, syncing in
                    tracking.isSyncing = syncing
                }
                .onChange(of: container.syncCoordinator.failingSince, initial: true) { _, since in
                    tracking.failingSince = since
                }
                .onChange(of: container.syncCoordinator.completionCount) { _, _ in
                    Task { await tracking.reload() }
                }
                .onChange(of: container.syncCoordinator.clockSkewDetected, initial: true) { _, skewed in
                    if skewed {
                        tracking.showClockSkewWarning()
                        container.syncCoordinator.dismissClockSkew()
                    }
                }
                .onChange(of: container.session.currentUser, initial: true) { _, user in container.updateCurrentUser(user) }
            }
        }
    }
}

private struct LoadingOrErrorView: View {
    let state: LoadState
    let retry: () -> Void

    var body: some View {
        VStack(spacing: NinaMetrics.space4) {
            if case .failed(let message) = state {
                MessageBanner(message: message)
                Button("common.retry", action: retry).buttonStyle(.nina(.primary))
            } else {
                ProgressView()
                Text("common.loading").font(.ninaCallout).foregroundStyle(Color(.textSecondary))
            }
        }
        .padding(NinaMetrics.gutter)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityElement(children: .combine)
    }
}
