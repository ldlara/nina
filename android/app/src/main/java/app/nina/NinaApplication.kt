package app.nina

import android.app.Application
import app.nina.data.sync.SyncRuntime
import app.nina.di.AppContainer
import app.nina.domain.tracking.MutationQueue
import app.nina.domain.tracking.SyncEngine

class NinaApplication : Application(), SyncRuntime {
    lateinit var container: AppContainer
        private set

    override val syncEngine: SyncEngine get() = container.syncEngine
    override val mutationQueue: MutationQueue get() = container.mutationQueue

    override fun onCreate() {
        super.onCreate()
        container = AppContainer(this)
    }
}
