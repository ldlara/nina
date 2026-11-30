package app.nina.sync

import androidx.test.core.app.ApplicationProvider
import app.nina.data.remote.NinaJson
import app.nina.data.remote.dto.PullResponseDto
import app.nina.data.repository.toTracked
import app.nina.data.sync.SyncStore
import app.nina.domain.tracking.SleepEvent
import app.nina.testutil.BABY_ID
import app.nina.testutil.SyncDevice
import app.nina.testutil.newServer
import kotlinx.coroutines.runBlocking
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

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [34], application = android.app.Application::class)
class SyncStoreTest {
    private val server = newServer()
    private lateinit var d: SyncDevice
    private lateinit var store: SyncStore

    @Before fun setUp() { d = SyncDevice(ApplicationProvider.getApplicationContext(), server); store = d.store; runBlocking { d.seedBaby() } }
    @After fun tearDown() { d.close(); server.shutdown() }

    private fun page(mode: String, hasMore: Boolean, next: String, vararg changes: String) = NinaJson.decodeFromString(
        PullResponseDto.serializer(),
        """{"mode":"$mode","baby_id":"$BABY_ID","has_more":$hasMore,"next_cursor":"$next","changes":[${changes.joinToString(",")}]}""",
    )

    private val common = """"baby_id":"$BABY_ID","tz":"America/Sao_Paulo","created_at":"2026-10-08T10:00:00Z","updated_at":"2026-10-08T10:00:00Z","last_modified_by":{"id":"u","display_name":"Ana"}"""
    private fun up(type: String, id: String, version: Int, body: String) =
        """{"op":"UPSERT","entity_type":"$type","entity_id":"$id","version":$version,"entity":{"id":"$id","version":$version,$common,$body}}"""
    private fun tomb(type: String, id: String, version: Int) = """{"op":"TOMBSTONE","entity_type":"$type","entity_id":"$id","version":$version,"deleted_at":"2026-10-08T10:00:00Z"}"""

    private suspend fun apply(p: PullResponseDto, seen: MutableSet<String> = HashSet()) = store.applyPullPage(BABY_ID, p, seen, 1L)

    @Test fun `mapeia os cinco tipos e tolera enum desconhecido e registro malformado`() = runBlocking {
        apply(page("DELTA", false, "D1",
            up("SLEEP_SESSION", "s1", 1, """"event_type":"SLEEP","sleep_type":"NAP","start_at":"2026-10-08T09:00:00Z","end_at":null,"source":"TIMER","notes":"n""""),
            up("FEEDING_SESSION", "f1", 1, """"event_type":"FEEDING","feeding_type":"BOTTLE","start_at":"2026-10-08T09:00:00Z","end_at":"2026-10-08T09:10:00Z","volume_ml":120,"milk_type":"FORMULA""""),
            up("PUMPING_SESSION", "p1", 1, """"event_type":"PUMPING","start_at":"2026-10-08T09:00:00Z","end_at":"2026-10-08T09:10:00Z","volume_ml":50,"side":"BOTH""""),
            up("DIAPER_EVENT", "d1", 1, """"event_type":"DIAPER","occurred_at":"2026-10-08T09:00:00Z","diaper_type":"NOVO_TIPO""""),
            """{"op":"UPSERT","entity_type":"WAKE_EVENT","entity_id":"w1","version":1,"entity":{"id":"w1","baby_id":"$BABY_ID","version":1,"sleep_session_id":"s1","started_at":"2026-10-08T09:30:00Z","ended_at":"2026-10-08T09:40:00Z","source":"MANUAL","created_at":"2026-10-08T10:00:00Z","updated_at":"2026-10-08T10:00:00Z"}}""",
            up("DIAPER_EVENT", "bad", 1, """"occurred_at":null"""),
        ))
        assertEquals(5, d.rows().size)
        assertNull(d.row("bad"))
        assertEquals("SYNCED", d.row("s1")!!.syncState)
        assertTrue(d.row("s1")!!.toTracked() is SleepEvent)
        assertEquals("s1", d.row("w1")!!.sleepSessionId)
        assertEquals(120, d.row("f1")!!.volumeMl)
        assertEquals("NOVO_TIPO", d.row("d1")!!.diaperType) // preservado; vira UNRECOGNIZED só na leitura
        assertEquals("Ana", d.row("s1")!!.lastModifiedByName)
        assertEquals("D1", store.cursor(BABY_ID))
    }

    @Test fun `delta ignora versao antiga e aplica a nova`() = runBlocking {
        apply(page("DELTA", false, "D1", up("DIAPER_EVENT", "d1", 3, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"WET"""")))
        apply(page("DELTA", false, "D2", up("DIAPER_EVENT", "d1", 2, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"DRY"""")))
        assertEquals("WET", d.row("d1")!!.diaperType)
        apply(page("DELTA", false, "D3", up("DIAPER_EVENT", "d1", 4, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"DRY"""")))
        assertEquals("DRY", d.row("d1")!!.diaperType); assertEquals(4, d.row("d1")!!.version)
    }

    @Test fun `tombstone remove o sono, os despertares e a fila pendente`() = runBlocking {
        apply(page("DELTA", false, "D1",
            up("SLEEP_SESSION", "s1", 1, """"sleep_type":"NAP","start_at":"2026-10-08T09:00:00Z","source":"MANUAL""""),
            """{"op":"UPSERT","entity_type":"WAKE_EVENT","entity_id":"w1","version":1,"entity":{"id":"w1","baby_id":"$BABY_ID","version":1,"sleep_session_id":"s1","started_at":"2026-10-08T09:30:00Z","ended_at":"2026-10-08T09:40:00Z","source":"MANUAL","created_at":"2026-10-08T10:00:00Z","updated_at":"2026-10-08T10:00:00Z"}}""",
        ))
        d.dao.setVersionAndState("s1", 1, "SYNCED")
        d.env.db.mutationDao().insert(app.nina.data.local.MutationEntity(
            mutationId = "m1", babyId = BABY_ID, entityType = "SLEEP_SESSION", entityId = "s1", op = "UPDATE", baseVersion = 1,
            clientCreatedAt = 1, deviceId = "x", payload = "{}", status = "PENDING", attempts = 0, nextAttemptAt = 0, lastErrorCode = null,
        ))
        apply(page("DELTA", false, "D2", tomb("SLEEP_SESSION", "s1", 2)))
        assertTrue(d.rows().isEmpty()); assertTrue(d.queue.snapshot().isEmpty())
    }

    @Test fun `snapshot remove o que sumiu mas preserva o que tem mutacao`() = runBlocking {
        val kept = d.diaper(); val gone = d.diaper(minutesAgo = 3)
        d.queue.markApplied(d.queue.snapshot().first { it.entityId == gone }.mutationId, 1) // gone: confirmado, sem fila
        apply(page("SNAPSHOT", false, "D9", up("DIAPER_EVENT", "other", 1, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"WET"""")))
        assertNull(d.row(gone)); assertNotNull(d.row(kept)); assertNotNull(d.row("other"))
    }

    @Test fun `snapshot em varias paginas so grava o cursor na ultima`() = runBlocking {
        val seen = HashSet<String>()
        apply(page("SNAPSHOT", true, "S5:1", up("DIAPER_EVENT", "a", 1, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"WET"""")), seen)
        assertNull(store.cursor(BABY_ID))
        apply(page("SNAPSHOT", false, "D5", up("DIAPER_EVENT", "b", 1, """"occurred_at":"2026-10-08T09:00:00Z","diaper_type":"WET"""")), seen)
        assertEquals("D5", store.cursor(BABY_ID)); assertEquals(2, d.rows().size)
    }

    @Test fun `BABY so atualiza bebe conhecido e preferencias sao ignoradas`() = runBlocking {
        val ignored = """{"op":"UPSERT","entity_type":"SLEEP_PREFERENCES","entity_id":"p","version":1,"entity":{"baby_id":"$BABY_ID"}}"""
        val unknown = """{"op":"UPSERT","entity_type":"BABY","entity_id":"zzz","version":9,"entity":{"id":"zzz"}}"""
        val r = apply(page("DELTA", false, "D1", ignored, unknown))
        assertEquals(2, r.skipped); assertNull(d.env.db.babyDao().get("zzz"))
    }

    @Test fun `purgeBaby apaga tudo do bebe`() = runBlocking {
        d.diaper(); store.purgeBaby(BABY_ID)
        assertTrue(d.rows().isEmpty()); assertTrue(d.queue.snapshot().isEmpty()); assertNull(d.env.db.babyDao().get(BABY_ID))
    }
}
