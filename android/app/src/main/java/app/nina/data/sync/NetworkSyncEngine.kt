package app.nina.data.sync

import app.nina.data.remote.NinaApi
import app.nina.data.remote.apiCall
import app.nina.data.remote.dto.MutationResultDto
import app.nina.data.remote.dto.PushResponseDto
import app.nina.domain.model.AppError
import app.nina.domain.model.MutationOp
import app.nina.domain.model.Outcome
import app.nina.domain.tracking.MutationQueue
import app.nina.domain.tracking.MutationStatus
import app.nina.domain.tracking.QueuedMutation
import app.nina.domain.tracking.RetryBackoff
import app.nina.domain.tracking.SyncEngine
import app.nina.domain.tracking.SyncRunResult
import app.nina.domain.tracking.SyncScheduler
import app.nina.domain.tracking.SyncStatus
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.intOrNull
import java.time.Clock
import java.time.Duration
import java.time.Instant

/** Resumo da última rodada (diagnóstico, testes e futuros avisos de UI, ex.: relógio errado). */
data class SyncReport(
    val applied: Int = 0,
    val duplicates: Int = 0,
    val rejected: Int = 0,
    val retried: Int = 0,
    /** Resultados com `resolution` diferente de `NONE` (merge/LWW/`DELETE_WINS`/sobreposição). */
    val conflicts: Int = 0,
    val pulledUpserts: Int = 0,
    val pulledTombstones: Int = 0,
    /** Ressincronizações completas (`410 SYNC_CURSOR_EXPIRED`). */
    val resyncs: Int = 0,
    val revokedBabies: List<String> = emptyList(),
    /** `CLIENT_CLOCK_SKEW` mais recente (segundos; positivo = relógio do aparelho adiantado): o app deve avisar. */
    val clockSkewSeconds: Long? = null,
)

/**
 * Motor de sync de rede (AND-003, ADR-0003): push em lotes de até 100 e pull incremental por cursor opaco, por bebê.
 *
 * Garantias:
 *  - **nada se perde**: a fila só perde uma mutação quando o servidor a aceitou (`APPLIED`/`DUPLICATE`) ou o usuário a
 *    descarta; falha de rede, 5xx e `TRANSIENT` voltam à fila com backoff; item em voo é devolvido se a rodada for cancelada;
 *  - **reenvio nunca duplica**: o `mutation_id` é a chave de idempotência no servidor (`DUPLICATE`);
 *  - **ordem**: a fila sai em FIFO e o lote respeita a ordem de inserção; push antes de pull, para o pull não competir
 *    com o que o usuário acabou de fazer;
 *  - uma rodada por vez ([gate]); pedidos feitos durante a rodada geram uma nova logo depois (canal conflado).
 */
class NetworkSyncEngine(
    private val api: NinaApi,
    private val queue: MutationQueue,
    private val store: SyncStore,
    private val deviceId: () -> String,
    private val clock: Clock = Clock.systemUTC(),
    private val isOnline: () -> Boolean = { true },
    private val isSignedIn: () -> Boolean = { true },
    private val scheduler: SyncScheduler = SyncScheduler.None,
    private val pullPageSize: Int = PULL_PAGE_SIZE,
) : SyncEngine {

    private val _status = MutableStateFlow<SyncStatus>(SyncStatus.Idle)
    override val status: StateFlow<SyncStatus> = _status.asStateFlow()

    private val _report = MutableStateFlow(SyncReport())
    val report: StateFlow<SyncReport> = _report.asStateFlow()

    private val gate = Mutex()
    private val triggers = Channel<Unit>(Channel.CONFLATED)

    /** Fim do `Retry-After` vigente (429): enquanto durar, nem push nem pull saem. Só em memória; o servidor repete o 429. */
    @Volatile private var pausedUntil: Instant? = null

    /** `426`: o app é velho demais. Não adianta insistir até atualizar. */
    @Volatile private var blockedBy: String? = null
    private var firstFailureAt: Instant? = null

    /** Consome os pedidos de [requestSync] no escopo do app. Os testes chamam [runScheduled] direto, sem escopo. */
    fun start(scope: CoroutineScope): Job = scope.launch {
        for (ignored in triggers) runRound()
    }

    override fun requestSync() {
        triggers.trySend(Unit)
        // Sem rede agora: garante que o WorkManager acorde quando houver (o processo pode morrer antes).
        if (!isOnline()) scheduler.ensureScheduled(Duration.ZERO)
    }

    /** "Tentar agora": zera o backoff dos itens em espera e roda já. */
    override suspend fun syncNow(): SyncRunResult {
        queue.retryNow()
        return runRound()
    }

    /** Rodada automática (WorkManager/abertura do app): respeita backoff por item e `Retry-After`. */
    override suspend fun runScheduled(): SyncRunResult = runRound()

    /** A rede voltou: o backoff acumulado por falhas anteriores não faz sentido mais. */
    suspend fun onNetworkRestored() {
        queue.retryNow()
        requestSync()
    }

    // ---- rodada -----------------------------------------------------------------------------------------------------
    private suspend fun runRound(): SyncRunResult = gate.withLock {
        when {
            !isSignedIn() -> return@withLock SyncRunResult.Failed(UNAUTHENTICATED)
            blockedBy != null -> return@withLock SyncRunResult.Failed(blockedBy)
            !isOnline() -> return@withLock SyncRunResult.Offline
        }
        _status.value = SyncStatus.Syncing
        _report.value = SyncReport()
        val result = try {
            rounds()
        } finally {
            // Cancelada no meio do envio (processo/Worker parado)? O que estava em voo volta à fila.
            withContext(NonCancellable) { queue.releaseInFlight() }
        }
        finish(result)
        result
    }

    private suspend fun rounds(): SyncRunResult {
        repeat(MAX_ROUNDS) {
            pushAll()?.let { return it }
            val pull = pullAll()
            pull.failure?.let { return it }
            // Depois de uma ressincronização, o que estava pendente é reenviado na mesma rodada.
            if (!(pull.resynced && hasEligible())) return SyncRunResult.Done
        }
        return SyncRunResult.Done
    }

    private suspend fun hasEligible(): Boolean {
        val now = clock.instant()
        return queue.snapshot().any { (it.status == MutationStatus.PENDING || it.status == MutationStatus.RETRY) && it.nextAttemptAt <= now }
    }

    private suspend fun finish(result: SyncRunResult) {
        val now = clock.instant()
        when {
            result is SyncRunResult.Done -> {
                firstFailureAt = null
                _status.value = SyncStatus.Idle
            }
            result is SyncRunResult.Failed && result.code !in SILENT_CODES -> {
                val since = firstFailureAt ?: now.also { firstFailureAt = it }
                _status.value = if (Duration.between(since, now) >= ERROR_GRACE) SyncStatus.Error(since, result.code) else SyncStatus.Idle
            }
            else -> _status.value = SyncStatus.Idle
        }
        scheduleFollowUp(now)
    }

    /** Ainda há o que enviar (backoff, rede caiu, 429)? Pede ao WorkManager que volte quando fizer sentido. */
    private suspend fun scheduleFollowUp(now: Instant) {
        val waiting = queue.snapshot().filter { it.status != MutationStatus.REJECTED }
        if (waiting.isEmpty() || blockedBy != null || !isSignedIn()) return
        val nextAttempt = waiting.filter { it.status == MutationStatus.RETRY }.minOfOrNull { it.nextAttemptAt }
        val wake = listOfNotNull(nextAttempt, pausedUntil).maxOrNull() ?: now
        scheduler.ensureScheduled(if (wake > now) Duration.between(now, wake) else Duration.ZERO)
    }

    // ---- push -------------------------------------------------------------------------------------------------------
    private sealed interface PushFailure {
        data class Abort(val result: SyncRunResult) : PushFailure
        data class Shrink(val limit: Int) : PushFailure
        data object Continue : PushFailure
    }

    /** `null` = fila esgotada (ou só com itens em espera); senão, o resultado que encerra a rodada. */
    private suspend fun pushAll(): SyncRunResult? {
        var limit = MutationQueue.MAX_BATCH
        repeat(MAX_BATCHES_PER_ROUND) {
            val now = clock.instant()
            pausedUntil?.takeIf { now < it }?.let { return SyncRunResult.Failed(RATE_LIMITED) }
            val batch = queue.nextBatch(now, limit)
            if (batch.isEmpty()) return null
            queue.markInFlight(batch.map { it.mutationId })
            when (val outcome = apiCall { api.pushMutations(MutationWire.pushRequest(deviceId(), batch)) }) {
                is Outcome.Success -> applyPush(batch, outcome.value)
                is Outcome.Failure -> when (val action = onPushFailure(batch, outcome.error)) {
                    is PushFailure.Abort -> return action.result
                    is PushFailure.Shrink -> limit = action.limit
                    PushFailure.Continue -> Unit
                }
            }
        }
        return null
    }

    private suspend fun onPushFailure(batch: List<QueuedMutation>, error: AppError): PushFailure {
        val now = clock.instant()
        return when {
            error is AppError.Network -> {
                retryAll(batch, NETWORK_ERROR, now)
                PushFailure.Abort(SyncRunResult.Offline)
            }
            error is AppError.Api -> onPushHttpFailure(batch, error, now)
            else -> {
                retryAll(batch, "UNEXPECTED", now)
                PushFailure.Abort(SyncRunResult.Failed("UNEXPECTED"))
            }
        }
    }

    private suspend fun onPushHttpFailure(batch: List<QueuedMutation>, error: AppError.Api, now: Instant): PushFailure = when (error.httpStatus) {
        429 -> {
            val wait = Duration.ofSeconds((error.retryAfterSeconds ?: DEFAULT_RETRY_AFTER_SECONDS).toLong())
            pausedUntil = now.plus(wait)
            retryAll(batch, error.code, now, wait)
            PushFailure.Abort(SyncRunResult.Failed(RATE_LIMITED))
        }
        // 413 (lote grande) e 400 (envelope inválido): divide até isolar a mutação culpada; uma sozinha é recusada.
        400, 413 -> if (batch.size > 1) {
            queue.releaseInFlight()
            PushFailure.Shrink(maxOf(1, batch.size / 2))
        } else {
            queue.markRejected(batch.first().mutationId, error.code)
            _report.update { it.copy(rejected = it.rejected + 1) }
            PushFailure.Continue
        }
        401 -> {
            queue.releaseInFlight() // o Authenticator já tentou renovar; a sessão é tratada pelo SessionManager
            PushFailure.Abort(SyncRunResult.Failed(UNAUTHENTICATED))
        }
        426 -> {
            queue.releaseInFlight()
            blockedBy = error.code
            PushFailure.Abort(SyncRunResult.Failed(error.code))
        }
        else -> {
            retryAll(batch, error.code, now)
            PushFailure.Abort(SyncRunResult.Failed(error.code))
        }
    }

    private suspend fun retryAll(batch: List<QueuedMutation>, code: String, now: Instant, retryAfter: Duration? = null) {
        batch.forEach { retry(it, code, now, retryAfter) }
    }

    private suspend fun retry(m: QueuedMutation, code: String, now: Instant, retryAfter: Duration? = null) {
        queue.markRetry(m.mutationId, code, RetryBackoff.nextAttemptAt(now, m.attempts, retryAfter))
        _report.update { it.copy(retried = it.retried + 1) }
    }

    private suspend fun applyPush(batch: List<QueuedMutation>, response: PushResponseDto) {
        val byId = response.results.associateBy { it.mutationId }
        val now = clock.instant()
        for (m in batch) {
            val result = byId[m.mutationId]
            if (result == null) retry(m, "MISSING_RESULT", now) else applyResult(m, result, now)
        }
    }

    private suspend fun applyResult(m: QueuedMutation, r: MutationResultDto, now: Instant) {
        r.warnings.firstOrNull { it.code == "CLIENT_CLOCK_SKEW" }?.let { w ->
            _report.update { it.copy(clockSkewSeconds = w.skewSeconds) }
        }
        when (r.status) {
            "APPLIED", "DUPLICATE" -> store.transaction {
                store.applyCanonical(m, r)
                // A versão canônica (não a do primeiro envio) vale também num DUPLICATE tardio.
                queue.markApplied(m.mutationId, (r.entity?.get("version") as? JsonPrimitive)?.intOrNull ?: r.version)
            }.also {
                _report.update {
                    it.copy(
                        applied = it.applied + if (r.status == "APPLIED") 1 else 0,
                        duplicates = it.duplicates + if (r.status == "DUPLICATE") 1 else 0,
                        conflicts = it.conflicts + if (r.resolution != null && r.resolution != "NONE") 1 else 0,
                    )
                }
            }
            "REJECTED" -> applyRejection(m, r, now)
            else -> retry(m, "UNKNOWN_STATUS", now)
        }
    }

    private suspend fun applyRejection(m: QueuedMutation, r: MutationResultDto, now: Instant) {
        val code = r.problem?.code ?: "REJECTED"
        when {
            code == "ACCESS_REVOKED" -> purge(m.babyId)
            // O servidor já excluiu: não ressuscita (contrato). O tombstone também chega pelo pull.
            code == "ENTITY_DELETED" -> store.discardEntity(m.entityId)
            // Excluir o que o servidor não conhece mais: o objetivo já está cumprido.
            code == "ENTITY_NOT_FOUND" && m.op == MutationOp.DELETE -> store.transaction { queue.markApplied(m.mutationId, null) }
            r.retryable == true || code == "TRANSIENT" -> return retry(m, code, now)
            else -> queue.markRejected(m.mutationId, code)
        }
        _report.update { it.copy(rejected = it.rejected + 1) }
    }

    private suspend fun purge(babyId: String) {
        store.purgeBaby(babyId)
        _report.update { it.copy(revokedBabies = it.revokedBabies + babyId) }
    }

    // ---- pull -------------------------------------------------------------------------------------------------------
    private class PullRound(val failure: SyncRunResult? = null, val resynced: Boolean = false)

    private sealed interface BabyPull {
        data class Done(val resynced: Boolean) : BabyPull
        data class Abort(val result: SyncRunResult) : BabyPull
    }

    private suspend fun pullAll(): PullRound {
        var resynced = false
        for (babyId in store.babyIds()) {
            when (val r = pullBaby(babyId)) {
                is BabyPull.Abort -> return PullRound(failure = r.result)
                is BabyPull.Done -> resynced = resynced || r.resynced
            }
        }
        return PullRound(resynced = resynced)
    }

    private suspend fun pullBaby(babyId: String): BabyPull {
        var cursor = store.cursor(babyId)
        var restarted = false
        val seen = HashSet<String>()
        repeat(MAX_PULL_PAGES) {
            val now = clock.instant()
            pausedUntil?.takeIf { now < it }?.let { return BabyPull.Abort(SyncRunResult.Failed(RATE_LIMITED)) }
            when (val outcome = apiCall { api.pullChanges(babyId, cursor, pullPageSize) }) {
                is Outcome.Success -> {
                    val page = outcome.value
                    if (page.babyId != babyId) return BabyPull.Abort(SyncRunResult.Failed("BABY_MISMATCH"))
                    val applied = store.applyPullPage(babyId, page, seen, now.toEpochMilli())
                    _report.update { it.copy(pulledUpserts = it.pulledUpserts + applied.upserts, pulledTombstones = it.pulledTombstones + applied.tombstones) }
                    if (!page.hasMore) return BabyPull.Done(restarted)
                    if (page.nextCursor == cursor) return BabyPull.Abort(SyncRunResult.Failed("CURSOR_STALLED"))
                    cursor = page.nextCursor
                }
                is Outcome.Failure -> {
                    val error = outcome.error
                    when {
                        // Cursor vencido ou inválido: ressincroniza do zero, sem tocar na fila de mutações pendentes.
                        error is AppError.Api && error.httpStatus == 410 && !restarted -> {
                            restarted = true
                            store.clearCursor(babyId)
                            seen.clear()
                            cursor = null
                            _report.update { it.copy(resyncs = it.resyncs + 1) }
                        }
                        error is AppError.Api && error.httpStatus == 403 && error.code == "ACCESS_REVOKED" -> {
                            purge(babyId)
                            return BabyPull.Done(false)
                        }
                        // Sem vínculo/bebê inexistente: nada a puxar; os demais bebês seguem.
                        error is AppError.Api && error.httpStatus == 404 -> return BabyPull.Done(restarted)
                        else -> return BabyPull.Abort(pullFailure(error, now))
                    }
                }
            }
        }
        return BabyPull.Abort(SyncRunResult.Failed("PULL_TOO_LONG"))
    }

    private fun pullFailure(error: AppError, now: Instant): SyncRunResult = when {
        error is AppError.Network -> SyncRunResult.Offline
        error is AppError.Api && error.httpStatus == 429 -> {
            pausedUntil = now.plusSeconds((error.retryAfterSeconds ?: DEFAULT_RETRY_AFTER_SECONDS).toLong())
            SyncRunResult.Failed(RATE_LIMITED)
        }
        error is AppError.Api && error.httpStatus == 401 -> SyncRunResult.Failed(UNAUTHENTICATED)
        error is AppError.Api && error.httpStatus == 426 -> SyncRunResult.Failed(error.code).also { blockedBy = error.code }
        error is AppError.Api -> SyncRunResult.Failed(error.code)
        else -> SyncRunResult.Failed("UNEXPECTED")
    }

    companion object {
        const val PULL_PAGE_SIZE = 200
        const val UNAUTHENTICATED = "UNAUTHENTICATED"
        const val RATE_LIMITED = "RATE_LIMITED"
        const val NETWORK_ERROR = "NETWORK"
        private const val DEFAULT_RETRY_AFTER_SECONDS = 60
        private const val MAX_ROUNDS = 5
        private const val MAX_BATCHES_PER_ROUND = 200
        private const val MAX_PULL_PAGES = 2_000

        /** Falhas que não são "erro de sync" para o indicador (a UI já mostra offline/pendências). */
        private val SILENT_CODES = setOf(UNAUTHENTICATED)
        private val ERROR_GRACE: Duration = Duration.ofMinutes(2)
    }
}
