package app.nina.data.sync

import android.content.Context
import androidx.work.BackoffPolicy
import androidx.work.CoroutineWorker
import androidx.work.Constraints
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import app.nina.domain.tracking.MutationQueue
import app.nina.domain.tracking.SyncEngine
import app.nina.domain.tracking.SyncRunResult
import app.nina.domain.tracking.SyncScheduler
import kotlinx.coroutines.flow.first
import java.time.Duration
import java.util.concurrent.TimeUnit

/** O que o [SyncWorker] precisa do app; implementado pela `Application` (e por uma falsa nos testes). */
interface SyncRuntime {
    val syncEngine: SyncEngine
    val mutationQueue: MutationQueue
}

/**
 * Trabalho **único** `nina-sync` com restrição de rede e backoff exponencial do WorkManager. `KEEP`: se já existe um
 * agendado (ou rodando), não cria outro. É a rede de segurança para quando o processo morre ou o aparelho está sem
 * rede; com o app aberto, quem sincroniza na hora é o próprio motor ([NetworkSyncEngine.start]).
 */
class WorkManagerSyncScheduler(context: Context) : SyncScheduler {
    private val appContext = context.applicationContext

    override fun ensureScheduled(delay: Duration) {
        val request = OneTimeWorkRequestBuilder<SyncWorker>()
            .setConstraints(Constraints.Builder().setRequiredNetworkType(NetworkType.CONNECTED).build())
            .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, BACKOFF_SECONDS, TimeUnit.SECONDS)
            .setInitialDelay(delay.toMillis().coerceAtLeast(0), TimeUnit.MILLISECONDS)
            .build()
        runCatching {
            WorkManager.getInstance(appContext).enqueueUniqueWork(UNIQUE_NAME, ExistingWorkPolicy.KEEP, request)
        }
    }

    companion object {
        const val UNIQUE_NAME = "nina-sync"
        private const val BACKOFF_SECONDS = 30L
    }
}

/** Uma rodada automática do motor. Sucesso encerra o trabalho único; `retry()` reentra com o backoff do WorkManager. */
class SyncWorker(context: Context, params: WorkerParameters) : CoroutineWorker(context, params) {
    override suspend fun doWork(): Result {
        val runtime = applicationContext as? SyncRuntime ?: return Result.success()
        return resultFor(runtime.syncEngine.runScheduled(), runtime.mutationQueue.observePendingCount().first())
    }

    companion object {
        /** Códigos em que insistir é inútil até o usuário agir (login, atualizar o app). */
        private val FINAL_CODES = setOf("UNAUTHENTICATED", "CLIENT_UPGRADE_REQUIRED")

        internal fun resultFor(run: SyncRunResult, pending: Int): Result = when {
            run is SyncRunResult.NotAvailable -> Result.success()
            run is SyncRunResult.Failed && run.code in FINAL_CODES -> Result.success()
            run is SyncRunResult.Done -> if (pending > 0) Result.retry() else Result.success() // itens em backoff: volta depois
            else -> Result.retry()
        }
    }
}
