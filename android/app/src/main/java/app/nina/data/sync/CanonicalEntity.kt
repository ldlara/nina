package app.nina.data.sync

import app.nina.data.local.EventEntity
import app.nina.data.repository.parseInstantOrNull
import app.nina.domain.model.SyncEntityType
import app.nina.domain.tracking.SyncState
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull

/**
 * Converte o estado canônico do servidor (`Event`/`WakeEvent` do contrato, vindo do pull ou de um resultado de push)
 * na linha local. É o inverso de [MutationWire]. Enums ficam como o servidor mandou (valor novo vira `UNRECOGNIZED`
 * só na leitura, ADR-0009). Devolve `null` se faltar campo obrigatório: um registro malformado nunca derruba o sync.
 */
internal object CanonicalEntity {

    /** Tipos de entidade do feed que viram linha em `tracking_event`. */
    val EVENT_TYPES: Set<String> = setOf(
        SyncEntityType.SLEEP_SESSION.name,
        SyncEntityType.FEEDING_SESSION.name,
        SyncEntityType.PUMPING_SESSION.name,
        SyncEntityType.DIAPER_EVENT.name,
        SyncEntityType.WAKE_EVENT.name,
    )

    fun toEntity(entityType: String, json: JsonObject, babyId: String, fallbackTz: String, existing: EventEntity?): EventEntity? {
        val id = json.text("id") ?: return null
        val version = json.int("version") ?: return null
        val tz = json.text("tz") ?: existing?.tz ?: fallbackTz
        val created = json.millis("created_at") ?: existing?.createdAt ?: return null
        val updated = json.millis("updated_at") ?: created
        val base = EventEntity(
            id = id, babyId = babyId, entityType = entityType, version = version, tz = tz, startAt = 0, endAt = null,
            sleepType = null, sleepSource = null, methodOrPlace = null, notes = null, feedingType = null, side = null,
            volumeMl = null, milkType = null, diaperType = null, sleepSessionId = null, wakeSource = null,
            lastModifiedByName = json.nested("last_modified_by")?.text("display_name") ?: existing?.lastModifiedByName,
            createdAt = created, updatedAt = updated, deleted = false, syncState = SyncState.SYNCED.name,
        )
        return when (entityType) {
            SyncEntityType.SLEEP_SESSION.name -> base.copy(
                startAt = json.millis("start_at") ?: return null, endAt = json.millis("end_at"),
                sleepType = json.text("sleep_type"), sleepSource = json.text("source"),
                methodOrPlace = json.text("method_or_place"), notes = json.text("notes"),
            )
            SyncEntityType.FEEDING_SESSION.name -> base.copy(
                startAt = json.millis("start_at") ?: return null, endAt = json.millis("end_at"),
                feedingType = json.text("feeding_type") ?: return null, side = json.text("side"),
                volumeMl = json.int("volume_ml"), milkType = json.text("milk_type"), notes = json.text("notes"),
            )
            SyncEntityType.PUMPING_SESSION.name -> base.copy(
                startAt = json.millis("start_at") ?: return null, endAt = json.millis("end_at"),
                volumeMl = json.int("volume_ml"), side = json.text("side"),
            )
            SyncEntityType.DIAPER_EVENT.name -> base.copy(
                startAt = json.millis("occurred_at") ?: return null,
                diaperType = json.text("diaper_type"), notes = json.text("notes"),
            )
            SyncEntityType.WAKE_EVENT.name -> base.copy(
                startAt = json.millis("started_at") ?: return null, endAt = json.millis("ended_at"),
                sleepSessionId = json.text("sleep_session_id") ?: return null, wakeSource = json.text("source"),
            )
            else -> null
        }
    }

    private fun JsonObject.primitive(key: String): JsonPrimitive? = (this[key] as? JsonPrimitive)?.takeIf { it !is JsonNull }
    private fun JsonObject.text(key: String): String? = primitive(key)?.contentOrNull
    private fun JsonObject.int(key: String): Int? = primitive(key)?.intOrNull
    private fun JsonObject.millis(key: String): Long? = text(key)?.let(::parseInstantOrNull)?.toEpochMilli()
    private fun JsonObject.nested(key: String): JsonObject? = this[key] as? JsonObject
}
