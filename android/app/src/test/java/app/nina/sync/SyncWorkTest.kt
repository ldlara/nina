package app.nina.sync

import android.app.Application
import android.content.Context
import androidx.test.core.app.ApplicationProvider
import androidx.work.ListenableWorker
import androidx.work.WorkInfo
import androidx.work.WorkManager
import androidx.work.testing.TestListenableWorkerBuilder
import androidx.work.testing.WorkManagerTestInitHelper
import androidx.work.Configuration
import app.nina.data.sync.SyncRuntime
import app.nina.data.sync.SyncWorker
import app.nina.data.sync.WorkManagerSyncScheduler
import app.nina.domain.tracking.MutationQueue
import app.nina.domain.tracking.SyncEngine
import app.nina.domain.tracking.SyncRunResult
import app.nina.domain.tracking.SyncStatus
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.time.Duration

class SyncTestApp : Application(), SyncRuntime {
    var next: SyncRunResult = SyncRunResult.Done
    var pending = 0
    override val syncEngine = object : SyncEngine {
        override val status: StateFlow<SyncStatus> = MutableStateFlow(SyncStatus.Idle)
        override fun requestSync() = Unit
        override suspend fun syncNow() = next
        override suspend fun runScheduled() = next
    }
    override val mutationQueue: MutationQueue get() = throw UnsupportedOperationException()
}

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = SyncTestApp::class)
class SyncWorkTest {
    private val ctx: Context get() = ApplicationProvider.getApplicationContext()

    @Test fun `trabalho unico com rede e KEEP`() {
        WorkManagerTestInitHelper.initializeTestWorkManager(ctx, Configuration.Builder().build())
        val s = WorkManagerSyncScheduler(ctx)
        s.ensureScheduled(Duration.ZERO); s.ensureScheduled(Duration.ofMinutes(5))
        val infos = WorkManager.getInstance(ctx).getWorkInfosForUniqueWork(WorkManagerSyncScheduler.UNIQUE_NAME).get()
        assertEquals(1, infos.size)
        assertEquals(WorkInfo.State.ENQUEUED, infos.single().state)
        assertTrue(infos.single().constraints.requiredNetworkType == androidx.work.NetworkType.CONNECTED)
    }

    @Test fun `mapeia o resultado da rodada para o Worker`() {
        assertEquals(ListenableWorker.Result.success(), SyncWorker.resultFor(SyncRunResult.Done, 0))
        assertEquals(ListenableWorker.Result.retry(), SyncWorker.resultFor(SyncRunResult.Done, 2)) // itens em backoff
        assertEquals(ListenableWorker.Result.retry(), SyncWorker.resultFor(SyncRunResult.Offline, 1))
        assertEquals(ListenableWorker.Result.retry(), SyncWorker.resultFor(SyncRunResult.Failed("HTTP_503"), 1))
        assertEquals(ListenableWorker.Result.success(), SyncWorker.resultFor(SyncRunResult.Failed("UNAUTHENTICATED"), 1))
        assertEquals(ListenableWorker.Result.success(), SyncWorker.resultFor(SyncRunResult.NotAvailable, 1))
    }
}
