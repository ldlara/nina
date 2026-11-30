package app.nina.testutil

import app.nina.data.remote.NinaJson
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.RecordedRequest
import okhttp3.mockwebserver.SocketPolicy
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put

/**
 * Servidor de sync em memória, no formato do contrato v1.0.1, para os testes do motor. Reproduz o que importa da semântica do
 * backend (`PushService`/`PullService`): idempotência por (dispositivo, `mutation_id`) com `DUPLICATE`, versão por entidade,
 * conflito por campo com `resolution`, `ENTITY_DELETED`/`ENTITY_NOT_FOUND`/`ENTITY_ID_UNAVAILABLE`, tombstone, snapshot
 * paginado com cursor opaco, delta colapsado, `410` e `403 ACCESS_REVOKED`. Respostas roteirizadas ([scripted]) têm
 * prioridade, para simular `429`, `5xx`, `TRANSIENT` e quedas de rede.
 */
class FakeSyncServer : Dispatcher() {
    class Stored(val id: String, val babyId: String, val type: String, val fields: MutableMap<String, JsonElement>, var version: Int) {
        var deleted = false
        val fieldVersions = HashMap<String, Int>()
    }

    private class Logged(val seq: Long, val babyId: String, val entityId: String)

    val entities = LinkedHashMap<String, Stored>()
    private val log = mutableListOf<Logged>()
    private var seq = 0L
    private val priors = HashMap<String, JsonObject>()

    /** Respostas fixas, consumidas antes da lógica normal (cada uma serve uma requisição). */
    val scripted = ArrayDeque<MockResponse>()

    /** Processa o push (efeito colateral) mas derruba a conexão sem responder: a resposta "se perdeu". */
    var dropNextPushResponse = false
    var expireNextCursor = false
    val revokedBabies = mutableSetOf<String>()

    val pushBodies = mutableListOf<JsonObject>()
    val pullQueries = mutableListOf<Map<String, String?>>()

    /** `mutation_id` na ordem em que o servidor os recebeu (inclui reenvios e requisições roteirizadas). */
    val receivedMutationIds: List<String> get() = pushBodies.flatMap { b -> b["mutations"]!!.jsonArray.map { it.jsonObject["mutation_id"]!!.jsonPrimitive.content } }
    val live: List<Stored> get() = entities.values.filter { !it.deleted }

    override fun dispatch(request: RecordedRequest): MockResponse {
        val url = request.requestUrl!!
        val isPush = request.method == "POST" && url.encodedPath.endsWith("/sync/push")
        val pushBody = if (isPush) NinaJson.parseToJsonElement(request.body.readUtf8()).jsonObject.also { pushBodies += it } else null
        scripted.removeFirstOrNull()?.let { return it }
        return when {
            pushBody != null -> push(pushBody)
            request.method == "GET" && url.encodedPath.endsWith("/sync/pull") -> pull(
                url.queryParameter("baby_id")!!, url.queryParameter("cursor"), url.queryParameter("limit")?.toInt() ?: 200,
            )
            else -> MockResponse().setResponseCode(404)
        }
    }

    // ---- push ---------------------------------------------------------------------------------------------------------
    private fun push(body: JsonObject): MockResponse {
        val device = body["device_id"]!!.jsonPrimitive.content
        val results = body["mutations"]!!.jsonArray.map { applyMutation(device, it.jsonObject) }
        if (dropNextPushResponse) {
            dropNextPushResponse = false
            return MockResponse().setSocketPolicy(SocketPolicy.DISCONNECT_AFTER_REQUEST)
        }
        return json(200, buildJsonObject { put("server_time", "2026-10-08T12:00:00Z"); put("results", JsonArray(results)) })
    }

    private fun applyMutation(device: String, m: JsonObject): JsonObject {
        val mid = m["mutation_id"]!!.jsonPrimitive.content
        val key = "$device|$mid"
        priors[key]?.let { return duplicate(m, it) }
        val result = when (m["op"]!!.jsonPrimitive.content) {
            "CREATE" -> create(m)
            "UPDATE" -> update(m)
            else -> delete(m)
        }
        if (result["status"]!!.jsonPrimitive.content == "APPLIED") priors[key] = result
        return result
    }

    private fun create(m: JsonObject): JsonObject {
        val id = m.text("entity_id")
        if (entities.containsKey(id)) return rejected(m, "ENTITY_ID_UNAVAILABLE", 409)
        val s = Stored(id, m.text("baby_id"), m.text("entity_type"), m["data"]!!.jsonObject.toMutableMap(), 1)
        s.fields.keys.forEach { s.fieldVersions[it] = 1 }
        entities[id] = s
        log += Logged(++seq, s.babyId, id)
        return applied(m, s, "NONE", emptyList(), withEntity = false)
    }

    private fun update(m: JsonObject): JsonObject {
        val s = entities[m.text("entity_id")]?.takeIf { it.babyId == m.text("baby_id") } ?: return rejected(m, "ENTITY_NOT_FOUND", 404)
        if (s.deleted) return rejected(m, "ENTITY_DELETED", 409)
        val base = m["base_version"]!!.jsonPrimitive.int
        val patch = m["data"]!!.jsonObject
        val clashing = patch.keys.filter { (s.fieldVersions[it] ?: 0) > base }
        val resolution = when {
            base >= s.version -> "NONE"
            clashing.isNotEmpty() -> "LWW_CLIENT_WON"
            else -> "MERGED"
        }
        s.version++
        patch.forEach { (k, v) -> s.fields[k] = v; s.fieldVersions[k] = s.version }
        log += Logged(++seq, s.babyId, s.id)
        val conflicts = clashing.map { buildJsonObject { put("field", it); put("kept", "CLIENT") } }
        return applied(m, s, resolution, conflicts, withEntity = resolution != "NONE")
    }

    private fun delete(m: JsonObject): JsonObject {
        val s = entities[m.text("entity_id")]?.takeIf { it.babyId == m.text("baby_id") } ?: return rejected(m, "ENTITY_NOT_FOUND", 404)
        if (s.deleted) return rejected(m, "ENTITY_DELETED", 409)
        s.deleted = true
        s.version++
        log += Logged(++seq, s.babyId, s.id)
        return applied(m, s, "NONE", emptyList(), withEntity = false)
    }

    private fun applied(m: JsonObject, s: Stored, resolution: String, conflicts: List<JsonObject>, withEntity: Boolean) = buildJsonObject {
        put("mutation_id", m.text("mutation_id"))
        put("status", "APPLIED")
        put("entity_type", s.type)
        put("entity_id", s.id)
        put("server_received_at", "2026-10-08T12:00:00Z")
        put("version", s.version)
        put("resolution", resolution)
        if (conflicts.isNotEmpty()) put("conflicts", JsonArray(conflicts))
        if (withEntity) put("entity", entityJson(s))
    }

    private fun duplicate(m: JsonObject, prior: JsonObject): JsonObject {
        val s = entities[m.text("entity_id")]
        return buildJsonObject {
            prior.forEach { (k, v) -> if (k != "status" && k != "entity" && k != "conflicts") put(k, v) }
            put("status", "DUPLICATE")
            put("entity", if (s != null && !s.deleted) entityJson(s) else JsonNull)
        }
    }

    private fun rejected(m: JsonObject, code: String, status: Int) = buildJsonObject {
        put("mutation_id", m.text("mutation_id"))
        put("status", "REJECTED")
        put("entity_type", m.text("entity_type"))
        put("entity_id", m.text("entity_id"))
        put("retryable", false)
        put("problem", problem(status, code))
    }

    // ---- pull ---------------------------------------------------------------------------------------------------------
    private fun pull(babyId: String, cursor: String?, limit: Int): MockResponse {
        pullQueries += mapOf("baby_id" to babyId, "cursor" to cursor, "limit" to limit.toString())
        if (babyId in revokedBabies) return problemResponse(403, "ACCESS_REVOKED")
        if (cursor != null && expireNextCursor) {
            expireNextCursor = false
            return problemResponse(410, "SYNC_CURSOR_EXPIRED")
        }
        return when {
            cursor == null -> snapshot(babyId, seq, 0, limit)
            cursor.startsWith("S") -> {
                val (h, idx) = cursor.drop(1).split(":")
                snapshot(babyId, h.toLong(), idx.toInt(), limit)
            }
            cursor.startsWith("D") -> delta(babyId, cursor.drop(1).toLong(), limit)
            else -> problemResponse(410, "SYNC_CURSOR_EXPIRED")
        }
    }

    private fun snapshot(babyId: String, head: Long, from: Int, limit: Int): MockResponse {
        val all = live.filter { it.babyId == babyId }
        val page = all.drop(from).take(limit)
        val hasMore = from + limit < all.size
        val changes = page.map { upsert(it) }
        return pullPage("SNAPSHOT", babyId, changes, hasMore, if (hasMore) "S$head:${from + limit}" else "D$head")
    }

    private fun delta(babyId: String, after: Long, limit: Int): MockResponse {
        val rows = log.filter { it.babyId == babyId && it.seq > after }
        val used = rows.take(limit)
        val hasMore = rows.size > limit
        val latest = log.filter { it.babyId == babyId }.groupBy { it.entityId }.mapValues { it.value.maxOf { l -> l.seq } }
        val changes = used.filter { latest[it.entityId] == it.seq }.map { row ->
            val s = entities[row.entityId]!!
            if (s.deleted) tombstone(s) else upsert(s)
        }
        val next = if (hasMore) used.last().seq else maxOf(after, seq)
        return pullPage("DELTA", babyId, changes, hasMore, "D$next")
    }

    private fun upsert(s: Stored) = buildJsonObject {
        put("op", "UPSERT"); put("entity_type", s.type); put("entity_id", s.id); put("version", s.version); put("entity", entityJson(s))
    }

    private fun tombstone(s: Stored) = buildJsonObject {
        put("op", "TOMBSTONE"); put("entity_type", s.type); put("entity_id", s.id); put("version", s.version); put("deleted_at", "2026-10-08T12:00:00Z")
    }

    private fun pullPage(mode: String, babyId: String, changes: List<JsonObject>, hasMore: Boolean, next: String) = json(
        200,
        buildJsonObject {
            put("mode", mode); put("baby_id", babyId); put("changes", JsonArray(changes)); put("has_more", hasMore)
            put("next_cursor", next); put("server_time", "2026-10-08T12:00:00Z")
        },
    )

    // ---- util ---------------------------------------------------------------------------------------------------------
    private fun entityJson(s: Stored): JsonObject = buildJsonObject {
        val eventType = mapOf("SLEEP_SESSION" to "SLEEP", "FEEDING_SESSION" to "FEEDING", "PUMPING_SESSION" to "PUMPING", "DIAPER_EVENT" to "DIAPER")[s.type]
        if (eventType != null) put("event_type", eventType)
        put("id", s.id); put("baby_id", s.babyId); put("version", s.version)
        put("tz", "America/Sao_Paulo")
        put("created_at", "2026-10-08T12:00:00Z"); put("updated_at", "2026-10-08T12:00:00Z")
        put("created_by", buildJsonObject { put("id", "u-1"); put("display_name", "Ana") })
        put("last_modified_by", buildJsonObject { put("id", "u-1"); put("display_name", "Ana") })
        s.fields.forEach { (k, v) -> put(k, v) }
    }

    private fun problem(status: Int, code: String) = buildJsonObject {
        put("type", "https://api.nina.app/problems/${code.lowercase()}"); put("title", code); put("status", status); put("code", code)
    }

    private fun problemResponse(status: Int, code: String) = MockResponse().setResponseCode(status)
        .setHeader("Content-Type", "application/problem+json").setBody(problem(status, code).toString())

    private fun json(status: Int, body: JsonObject) = MockResponse().setResponseCode(status)
        .setHeader("Content-Type", "application/json").setBody(body.toString())

    private fun JsonObject.text(key: String) = this[key]!!.jsonPrimitive.content

    /** Escreve direto no servidor, como se outro aparelho tivesse enviado (cria um evento de fralda). */
    fun seedDiaper(id: String, babyId: String, occurredAt: String = "2026-10-08T11:00:00Z", type: String = "WET"): Stored {
        val s = Stored(
            id, babyId, "DIAPER_EVENT",
            mutableMapOf("occurred_at" to JsonPrimitive(occurredAt), "diaper_type" to JsonPrimitive(type), "tz" to JsonPrimitive("America/Sao_Paulo")),
            1,
        )
        s.fields.keys.forEach { s.fieldVersions[it] = 1 }
        entities[id] = s
        log += Logged(++seq, babyId, id)
        return s
    }

    /** Edita direto no servidor (outro aparelho), sem passar pelo `mutation_id`. */
    fun serverEdit(id: String, vararg changes: Pair<String, JsonElement>) {
        val s = entities.getValue(id)
        s.version++
        changes.forEach { (k, v) -> s.fields[k] = v; s.fieldVersions[k] = s.version }
        log += Logged(++seq, s.babyId, id)
    }

    fun serverDelete(id: String) {
        val s = entities.getValue(id)
        s.deleted = true
        s.version++
        log += Logged(++seq, s.babyId, id)
    }
}
