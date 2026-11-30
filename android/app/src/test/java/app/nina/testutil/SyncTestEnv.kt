package app.nina.testutil

import android.content.Context
import app.nina.data.local.EventEntity
import app.nina.data.remote.HeadersInterceptor
import app.nina.data.remote.NetworkFactory
import app.nina.data.session.SessionManager
import app.nina.data.sync.NetworkSyncEngine
import app.nina.data.sync.SyncStore
import app.nina.domain.model.DiaperType
import app.nina.domain.tracking.DiaperDraft
import app.nina.domain.tracking.SaveResult
import app.nina.domain.tracking.SyncScheduler
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import java.time.Duration

/**
 * "Um aparelho" para os testes de sync: Room em memória + repositório/fila reais + [NetworkSyncEngine] real falando com um
 * [MockWebServer] (normalmente servido por um [FakeSyncServer]). Vários [SyncDevice] no mesmo servidor simulam vários
 * aparelhos da mesma conta (ids de dispositivo e de registro distintos).
 */
class SyncDevice(
    context: Context,
    val server: MockWebServer,
    val deviceId: String = DEVICE_ID,
    idPrefix: String = "00000000-0000-4000-8000",
    val clock: TestClock = TestClock(),
    var online: Boolean = true,
    var signedIn: Boolean = true,
    pullPageSize: Int = NetworkSyncEngine.PULL_PAGE_SIZE,
) {
    val env = TrackingEnv(context, clock, deviceId = deviceId, idPrefix = idPrefix)
    val dao get() = env.db.trackingDao()
    val queue get() = env.queue
    val store = SyncStore(env.db)

    /** Chamadas a `ensureScheduled` (o WorkManager é falso aqui). */
    val scheduled = mutableListOf<Duration>()

    private val session = SessionManager(FakeTokenStore(null))
    private val client = NetworkFactory.okHttp(HeadersInterceptor(session)).newBuilder().retryOnConnectionFailure(false).build()
    val api = NetworkFactory.api(server.url("/v1/").toString(), client)

    val engine = NetworkSyncEngine(
        api = api, queue = env.queue, store = store, deviceId = { deviceId }, clock = clock,
        isOnline = { online }, isSignedIn = { signedIn },
        scheduler = object : SyncScheduler { override fun ensureScheduled(delay: Duration) { scheduled += delay } },
        pullPageSize = pullPageSize,
    )

    suspend fun seedBaby() = env.seedBaby()

    suspend fun diaper(type: DiaperType = DiaperType.WET, minutesAgo: Long = 0): String =
        (env.repo.create(BABY_ID, DiaperDraft(clock.now.minus(Duration.ofMinutes(minutesAgo)), type)) as SaveResult.Saved).value.id

    suspend fun row(id: String): EventEntity? = dao.get(id)
    suspend fun rows(): List<EventEntity> = dao.idsForBaby(BABY_ID).mapNotNull { dao.get(it) }.sortedBy { it.id }

    fun close() = env.close()
}

fun newServer(fake: FakeSyncServer = FakeSyncServer()): MockWebServer = MockWebServer().apply { dispatcher = fake; start() }

/** Resposta de push roteirizada com um único resultado. */
fun pushBody(vararg results: JsonObject): MockResponse = MockResponse().setResponseCode(200).setHeader("Content-Type", "application/json")
    .setBody(buildJsonObject {
        put("server_time", "2026-10-08T12:00:00Z")
        put("results", kotlinx.serialization.json.JsonArray(results.toList()))
    }.toString())

fun problemBody(status: Int, code: String, retryAfter: Int? = null): MockResponse = MockResponse().setResponseCode(status)
    .setHeader("Content-Type", "application/problem+json")
    .apply { if (retryAfter != null) setHeader("Retry-After", retryAfter.toString()) }
    .setBody(
        buildJsonObject {
            put("type", "https://api.nina.app/problems/${code.lowercase()}"); put("title", code); put("status", status); put("code", code)
            if (retryAfter != null) put("retry_after_seconds", retryAfter)
        }.toString(),
    )

fun rejectedResult(mutationId: String, code: String, retryable: Boolean = false, entityId: String? = null): JsonObject = buildJsonObject {
    put("mutation_id", mutationId)
    put("status", "REJECTED")
    if (entityId != null) put("entity_id", entityId)
    put("retryable", retryable)
    put("problem", buildJsonObject { put("type", "https://api.nina.app/problems/x"); put("title", code); put("status", 409); put("code", code) })
}
