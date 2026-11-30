package app.nina.sync

import androidx.test.core.app.ApplicationProvider
import app.nina.domain.model.DiaperType
import app.nina.domain.tracking.MutationStatus
import app.nina.domain.tracking.SyncRunResult
import app.nina.domain.tracking.SyncStatus
import app.nina.testutil.BABY_ID
import app.nina.testutil.FakeSyncServer
import app.nina.testutil.SyncDevice
import app.nina.testutil.newServer
import app.nina.testutil.problemBody
import app.nina.testutil.pushBody
import app.nina.testutil.rejectedResult
import kotlinx.coroutines.GlobalScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.SocketPolicy
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.time.Duration

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = android.app.Application::class)
class NetworkSyncEngineTest {
    private lateinit var fake: FakeSyncServer
    private lateinit var server: MockWebServer
    private lateinit var d: SyncDevice

    @Before fun setUp() {
        fake = FakeSyncServer()
        server = newServer(fake)
        d = SyncDevice(ApplicationProvider.getApplicationContext(), server)
        runBlocking { d.seedBaby() }
    }

    @After fun tearDown() { d.close(); server.shutdown() }

    private suspend fun onlyMutationId() = d.queue.snapshot().single().mutationId

    @Test fun `push feliz aplica limpa a fila e grava a versao do servidor`() = runBlocking {
        val id = d.diaper()
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertTrue(d.queue.snapshot().isEmpty())
        val row = d.row(id)!!
        assertEquals(1, row.version)
        assertEquals("SYNCED", row.syncState)
        assertEquals(1, fake.live.size)
        val m = fake.pushBodies.single()["mutations"]!!.jsonArray.single().jsonObject
        assertEquals("CREATE", m["op"]!!.jsonPrimitive.content)
        assertEquals("DIAPER_EVENT", m["entity_type"]!!.jsonPrimitive.content)
        assertEquals(0, m["base_version"]!!.jsonPrimitive.content.toInt())
        assertEquals("/v1/sync/push", server.takeRequest().path)
        assertTrue(server.takeRequest().path!!.startsWith("/v1/sync/pull?baby_id=$BABY_ID"))
        assertEquals(SyncStatus.Idle, d.engine.status.value)
    }

    @Test fun `resposta perdida e reenvio viram DUPLICATE sem duplicar`() = runBlocking {
        val id = d.diaper()
        fake.dropNextPushResponse = true
        assertEquals(SyncRunResult.Offline, d.engine.syncNow())
        assertEquals(1, fake.live.size) // o servidor aplicou
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.RETRY, m.status)
        assertEquals(1, m.attempts)
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertTrue(d.queue.snapshot().isEmpty())
        assertEquals(1, fake.live.size)
        assertEquals(2, fake.receivedMutationIds.size)
        assertEquals(1, fake.receivedMutationIds.toSet().size)
        assertEquals(1, d.row(id)!!.version)
    }

    @Test fun `rejeicao definitiva fica na fila marcada e o registro vira FAILED`() = runBlocking {
        val id = d.diaper()
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "VALIDATION_FAILED", entityId = id))
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.REJECTED, m.status)
        assertEquals("VALIDATION_FAILED", m.lastErrorCode)
        assertEquals("FAILED", d.row(id)!!.syncState)
        // o pull seguinte (snapshot sem o registro) não apaga o que o usuário ainda tem pendente/recusado
        assertNotNull(d.row(id))
        val pushes = fake.pushBodies.size
        d.engine.syncNow()
        assertEquals(pushes, fake.pushBodies.size)
    }

    @Test fun `TRANSIENT volta com backoff e so reenvia depois do prazo`() = runBlocking {
        d.diaper()
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "TRANSIENT", retryable = true))
        d.engine.runScheduled()
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.RETRY, m.status)
        assertEquals(1, m.attempts)
        assertEquals(d.clock.now.plusSeconds(5), m.nextAttemptAt)
        assertEquals(Duration.ofSeconds(5), d.scheduled.last())
        d.engine.runScheduled()
        assertEquals(1, fake.pushBodies.size) // ainda em backoff
        d.clock.advance(Duration.ofSeconds(5))
        d.engine.runScheduled()
        assertTrue(d.queue.snapshot().isEmpty())
        assertEquals(1, fake.live.size)
    }

    @Test fun `conflito MERGED aplica o estado canonico do servidor`() = runBlocking {
        val id = d.diaper()
        d.engine.syncNow()
        fake.serverEdit(id, "notes" to JsonPrimitive("do outro aparelho"))
        d.env.repo.update(id, app.nina.domain.tracking.DiaperDraft(d.dao.get(id)!!.startAt.let(java.time.Instant::ofEpochMilli), DiaperType.DRY, null))
        d.engine.syncNow()
        val row = d.row(id)!!
        assertEquals("DRY", row.diaperType)
        assertEquals("do outro aparelho", row.notes)
        assertEquals(3, row.version)
        assertEquals(1, d.engine.report.value.conflicts)
        assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `conflito no mesmo campo LWW_CLIENT_WON mantem o valor local e a versao nova`() = runBlocking {
        val id = d.diaper()
        d.engine.syncNow()
        fake.serverEdit(id, "diaper_type" to JsonPrimitive("DIRTY"))
        d.env.repo.update(id, app.nina.domain.tracking.DiaperDraft(java.time.Instant.ofEpochMilli(d.dao.get(id)!!.startAt), DiaperType.DRY, null))
        d.engine.syncNow()
        assertEquals("DRY", d.row(id)!!.diaperType)
        assertEquals("DRY", fake.entities.getValue(id).fields["diaper_type"]!!.jsonPrimitive.content)
        assertEquals(3, d.row(id)!!.version)
    }

    @Test fun `pull nao sobrescreve edicao local pendente e o reenvio resolve`() = runBlocking {
        val id = d.diaper()
        d.engine.syncNow()
        d.env.repo.update(id, app.nina.domain.tracking.DiaperDraft(java.time.Instant.ofEpochMilli(d.dao.get(id)!!.startAt), DiaperType.DRY, "local"))
        fake.serverEdit(id, "notes" to JsonPrimitive("servidor"))
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "TRANSIENT", retryable = true))
        d.engine.runScheduled()
        assertEquals("local", d.row(id)!!.notes)
        assertEquals(1, d.row(id)!!.version)
        d.clock.advance(Duration.ofSeconds(6))
        d.engine.runScheduled()
        assertEquals("local", d.row(id)!!.notes)
        assertEquals(3, d.row(id)!!.version)
        assertEquals("local", fake.entities.getValue(id).fields["notes"]!!.jsonPrimitive.content)
    }

    @Test fun `pull aplica upsert e tombstone`() = runBlocking {
        val a = d.diaper(); val b = d.diaper(minutesAgo = 5)
        d.engine.syncNow()
        fake.serverDelete(b)
        fake.seedDiaper("00000000-0000-4000-8000-0000000000aa", BABY_ID)
        d.engine.syncNow()
        assertNotNull(d.row(a)); assertNull(d.row(b)); assertNotNull(d.row("00000000-0000-4000-8000-0000000000aa"))
        assertEquals(1, d.engine.report.value.pulledTombstones)
    }

    @Test fun `410 refaz o snapshot preserva a fila e remove o que o servidor nao tem mais`() = runBlocking {
        val gone = d.diaper(); val kept = d.diaper(minutesAgo = 5)
        d.engine.syncNow()
        assertNotNull(d.store.cursor(BABY_ID))
        fake.serverDelete(gone)
        fake.expireNextCursor = true
        val pending = d.diaper(minutesAgo = 9)
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "TRANSIENT", retryable = true))
        d.engine.runScheduled()
        assertEquals(1, d.engine.report.value.resyncs)
        assertNull(d.row(gone)); assertNotNull(d.row(kept))
        assertNotNull(d.row(pending))
        assertEquals(1, d.queue.snapshot().size)
        assertTrue(d.store.cursor(BABY_ID)!!.startsWith("D"))
        d.clock.advance(Duration.ofSeconds(6))
        d.engine.runScheduled()
        assertTrue(d.queue.snapshot().isEmpty())
        assertEquals(2, fake.live.size)
    }

    @Test fun `snapshot interrompido nao grava cursor nem apaga nada`() = runBlocking {
        val small = SyncDevice(ApplicationProvider.getApplicationContext(), server, deviceId = "dev-small", idPrefix = "00000000-0000-4000-8001", pullPageSize = 2)
        small.seedBaby()
        repeat(5) { fake.seedDiaper("10000000-0000-4000-8000-00000000000$it", BABY_ID) }
        val stale = small.diaper()
        small.queue.snapshot().forEach { small.queue.markApplied(it.mutationId, 1) } // local "sincronizado" que o servidor não tem
        fake.scripted += problemBody(500, "INTERNAL") // push nada (fila vazia): a primeira requisição é o pull
        assertTrue(small.engine.syncNow() is SyncRunResult.Failed)
        assertNull(small.store.cursor(BABY_ID))
        assertEquals(SyncRunResult.Done, small.engine.syncNow())
        assertEquals(5, small.rows().size) // stale removido ao fim do snapshot completo, em 3 páginas
        assertNull(small.row(stale))
        assertEquals(3, fake.pullQueries.size) // a falha roteirizada não conta; 3 páginas de 2
        small.close()
    }

    @Test fun `403 ACCESS_REVOKED no pull apaga o bebe e a fila dele`() = runBlocking {
        d.diaper(); d.engine.syncNow()
        d.diaper()
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "TRANSIENT", retryable = true))
        fake.revokedBabies += BABY_ID
        d.engine.runScheduled()
        assertTrue(d.rows().isEmpty()); assertTrue(d.queue.snapshot().isEmpty())
        assertNull(d.env.db.babyDao().get(BABY_ID)); assertNull(d.store.cursor(BABY_ID))
        assertEquals(listOf(BABY_ID), d.engine.report.value.revokedBabies)
    }

    @Test fun `ACCESS_REVOKED por mutacao tambem apaga`() = runBlocking {
        d.diaper()
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "ACCESS_REVOKED"))
        d.engine.syncNow()
        assertTrue(d.rows().isEmpty()); assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `429 respeita Retry-After sem novas requisicoes`() = runBlocking {
        d.diaper()
        fake.scripted += problemBody(429, "QUOTA_EXCEEDED", retryAfter = 120)
        assertEquals(SyncRunResult.Failed("RATE_LIMITED"), d.engine.syncNow())
        val m = d.queue.snapshot().single()
        assertEquals(d.clock.now.plusSeconds(120), m.nextAttemptAt)
        assertEquals(Duration.ofSeconds(120), d.scheduled.last())
        val n = server.requestCount
        d.clock.advance(Duration.ofSeconds(60))
        assertEquals(SyncRunResult.Failed("RATE_LIMITED"), d.engine.syncNow()) // até "Tentar agora" espera
        assertEquals(n, server.requestCount)
        d.clock.advance(Duration.ofSeconds(61))
        assertEquals(SyncRunResult.Done, d.engine.runScheduled())
        assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `erro de rede mantem tudo com backoff`() = runBlocking {
        val id = d.diaper()
        fake.scripted += MockResponse().setSocketPolicy(SocketPolicy.DISCONNECT_AFTER_REQUEST)
        assertEquals(SyncRunResult.Offline, d.engine.syncNow())
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.RETRY, m.status); assertEquals("NETWORK", m.lastErrorCode)
        assertNotNull(d.row(id))
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `5xx vira retry e o status so vira erro depois da tolerancia`() = runBlocking {
        d.diaper()
        fake.scripted += problemBody(503, "UNAVAILABLE")
        assertEquals(SyncRunResult.Failed("UNAVAILABLE"), d.engine.syncNow())
        assertEquals(SyncStatus.Idle, d.engine.status.value)
        d.clock.advance(Duration.ofMinutes(3))
        fake.scripted += problemBody(503, "UNAVAILABLE")
        d.engine.syncNow()
        assertTrue(d.engine.status.value is SyncStatus.Error)
        d.engine.syncNow()
        assertEquals(SyncStatus.Idle, d.engine.status.value)
    }

    @Test fun `cancelar a rodada devolve o item em voo a fila`() = runBlocking {
        d.diaper()
        fake.scripted += MockResponse().setHeadersDelay(5, java.util.concurrent.TimeUnit.SECONDS).setResponseCode(200)
        val job: Job = kotlinx.coroutines.GlobalScope.launch { d.engine.syncNow() }
        withTimeout(5000) { while (d.queue.snapshot().none { it.status == MutationStatus.IN_FLIGHT }) delay(10) }
        job.cancelAndJoin()
        assertEquals(MutationStatus.PENDING, d.queue.snapshot().single().status)
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertEquals(1, fake.live.size)
    }

    @Test fun `reinicio com item em voo reenvia sem duplicar`() = runBlocking {
        d.diaper()
        fake.dropNextPushResponse = true
        d.engine.syncNow() // servidor aplicou, resposta perdida
        d.queue.markInFlight(d.queue.snapshot().map { it.mutationId }) // "processo morreu em voo"
        assertEquals(MutationStatus.IN_FLIGHT, d.queue.snapshot().single().status)
        d.queue.releaseInFlight() // o que o AppContainer faz ao abrir
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertEquals(1, fake.live.size); assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `ordem preservada em lotes de 100 e reenvio total e idempotente`() = runBlocking {
        val ids = (0 until 130).map { d.diaper(minutesAgo = it.toLong()) }
        val order = d.queue.snapshot().map { it.mutationId }
        fake.dropNextPushResponse = true
        d.engine.syncNow()
        d.engine.syncNow()
        assertEquals(listOf(100, 100, 30), fake.pushBodies.map { it["mutations"]!!.jsonArray.size })
        assertEquals(order, fake.receivedMutationIds.take(100) + fake.receivedMutationIds.drop(200))
        assertEquals(130, fake.live.size)
        assertEquals(ids.toSet(), d.rows().map { it.id }.toSet())
        assertTrue(d.rows().all { it.version == 1 && it.syncState == "SYNCED" })
    }

    @Test fun `413 divide o lote ate caber`() = runBlocking {
        repeat(4) { d.diaper(minutesAgo = it.toLong()) }
        fake.scripted += problemBody(413, "PAYLOAD_TOO_LARGE")
        assertEquals(SyncRunResult.Done, d.engine.syncNow())
        assertEquals(listOf(4, 2, 2), fake.pushBodies.map { it["mutations"]!!.jsonArray.size })
        assertEquals(4, fake.live.size)
    }

    @Test fun `400 isola e recusa a mutacao culpada`() = runBlocking {
        d.diaper()
        fake.scripted += problemBody(400, "VALIDATION_FAILED")
        d.engine.syncNow()
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.REJECTED, m.status); assertEquals("VALIDATION_FAILED", m.lastErrorCode)
    }

    @Test fun `sem login ou sem rede nada sai`() = runBlocking {
        d.diaper()
        d.signedIn = false
        assertEquals(SyncRunResult.Failed("UNAUTHENTICATED"), d.engine.syncNow())
        d.signedIn = true; d.online = false
        assertEquals(SyncRunResult.Offline, d.engine.syncNow())
        assertEquals(0, server.requestCount)
        assertEquals(1, d.queue.snapshot().size)
        d.engine.requestSync()
        assertEquals(1, d.scheduled.size)
    }

    @Test fun `426 bloqueia ate atualizar sem consumir tentativas`() = runBlocking {
        d.diaper()
        fake.scripted += problemBody(426, "CLIENT_UPGRADE_REQUIRED")
        assertEquals(SyncRunResult.Failed("CLIENT_UPGRADE_REQUIRED"), d.engine.syncNow())
        val m = d.queue.snapshot().single()
        assertEquals(MutationStatus.PENDING, m.status); assertEquals(0, m.attempts)
        val n = server.requestCount
        d.engine.syncNow()
        assertEquals(n, server.requestCount)
    }

    @Test fun `ENTITY_DELETED descarta o registro local e DELETE_WINS tambem`() = runBlocking {
        val a = d.diaper()
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "ENTITY_DELETED", entityId = a))
        d.engine.syncNow()
        assertNull(d.row(a)); assertTrue(d.queue.snapshot().isEmpty())
        val b = d.diaper()
        val mid = onlyMutationId()
        fake.scripted += pushBody(buildJsonObject {
            put("mutation_id", mid); put("status", "APPLIED"); put("entity_id", b); put("version", 2)
            put("resolution", "DELETE_WINS"); put("entity", JsonNull)
        })
        d.engine.syncNow()
        assertNull(d.row(b)); assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `excluir o que o servidor nao conhece conclui a exclusao`() = runBlocking {
        val a = d.diaper(); d.engine.syncNow()
        d.env.repo.delete(a)
        fake.scripted += pushBody(rejectedResult(onlyMutationId(), "ENTITY_NOT_FOUND", entityId = a))
        d.engine.syncNow()
        assertNull(d.row(a)); assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `requestSync dispara a rodada no escopo do app`() = runBlocking {
        d.diaper()
        val job = d.engine.start(this)
        d.engine.requestSync()
        withTimeout(10_000) { while (d.queue.snapshot().isNotEmpty()) delay(20) }
        job.cancel()
        assertEquals(1, fake.live.size)
    }

    @Test fun `dois aparelhos convergem`() = runBlocking {
        val ctx = ApplicationProvider.getApplicationContext<android.content.Context>()
        val b = SyncDevice(ctx, server, deviceId = "dev-b", idPrefix = "00000000-0000-4000-8002")
        b.seedBaby()
        val x = d.diaper(); val y = d.diaper(minutesAgo = 10); val z = d.diaper(minutesAgo = 20)
        d.engine.syncNow(); b.engine.syncNow()
        assertEquals(d.rows().map { it.id }, b.rows().map { it.id })
        // edições concorrentes em campos distintos; exclusão contra edição
        d.env.repo.update(x, app.nina.domain.tracking.DiaperDraft(java.time.Instant.ofEpochMilli(d.row(x)!!.startAt), DiaperType.DRY, null))
        b.env.repo.update(x, app.nina.domain.tracking.DiaperDraft(java.time.Instant.ofEpochMilli(b.row(x)!!.startAt), DiaperType.WET, "b"))
        d.env.repo.delete(y)
        b.env.repo.update(y, app.nina.domain.tracking.DiaperDraft(java.time.Instant.ofEpochMilli(b.row(y)!!.startAt), DiaperType.DIRTY, "b"))
        d.engine.syncNow(); b.engine.syncNow(); d.engine.syncNow()
        val ra = d.rows(); val rb = b.rows()
        assertEquals(listOf(x, z).sorted(), ra.map { it.id })
        assertEquals(ra.map { Triple(it.id, it.version, it.diaperType to it.notes) }, rb.map { Triple(it.id, it.version, it.diaperType to it.notes) })
        assertEquals(fake.live.map { it.id }.sorted(), ra.map { it.id })
        assertTrue(d.queue.snapshot().isEmpty() && b.queue.snapshot().isEmpty())
        b.close()
    }
}
