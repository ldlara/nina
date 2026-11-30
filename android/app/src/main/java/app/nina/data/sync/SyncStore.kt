package app.nina.data.sync

import androidx.room.withTransaction
import app.nina.data.local.NinaDatabase
import app.nina.data.local.SyncCursorEntity
import app.nina.data.remote.NinaJson
import app.nina.data.remote.dto.BabyDto
import app.nina.data.remote.dto.MutationResultDto
import app.nina.data.remote.dto.PullChangeDto
import app.nina.data.remote.dto.PullResponseDto
import app.nina.data.repository.toDomain
import app.nina.data.repository.toEntity
import app.nina.domain.model.MutationOp
import app.nina.domain.model.SyncEntityType
import app.nina.domain.tracking.QueuedMutation

/** Contadores de uma página de pull aplicada (diagnóstico e testes). */
data class PullApplied(val upserts: Int = 0, val tombstones: Int = 0, val skipped: Int = 0)

/**
 * Tudo o que o motor de sync grava no Room além da fila: entidades vindas do servidor (pull e estado canônico de push),
 * cursor por bebê e remoção dos dados de um bebê. Cada operação é uma transação.
 *
 * Regra central: **o que o usuário ainda não enviou nunca é sobrescrito**. Se existe qualquer mutação local para a
 * entidade (pendente, em voo, em retry ou recusada), o conteúdo local fica como está; a versão do servidor é
 * reconciliada quando a mutação for aplicada (o resultado traz o estado canônico) ou recusada.
 */
class SyncStore(private val database: NinaDatabase) {
    private val events = database.trackingDao()
    private val mutations = database.mutationDao()
    private val cursors = database.syncCursorDao()
    private val babies = database.babyDao()
    private val memberships = database.membershipDao()

    suspend fun <T> transaction(block: suspend () -> T): T = database.withTransaction { block() }

    // ---- cursor por bebê (por dispositivo: vive no Room local e some com o logout) -----------------------------------
    suspend fun cursor(babyId: String): String? = cursors.get(babyId)?.cursor
    suspend fun clearCursor(babyId: String) = cursors.delete(babyId)
    suspend fun babyIds(): List<String> = babies.ids()

    // ---- pull -------------------------------------------------------------------------------------------------------
    /**
     * Aplica uma página de pull. [seen] acumula os ids entregues num snapshot; na última página do snapshot, o que o
     * servidor não entregou e o usuário não tem pendente é removido (o servidor é a verdade). O cursor só é gravado
     * em delta ou na **última** página do snapshot: um snapshot interrompido recomeça do zero, sem estado pela metade.
     */
    suspend fun applyPullPage(babyId: String, page: PullResponseDto, seen: MutableSet<String>, nowMillis: Long): PullApplied =
        database.withTransaction {
            val snapshot = page.mode == "SNAPSHOT"
            val fallbackTz = babies.get(babyId)?.timezone ?: "UTC"
            var upserts = 0
            var tombstones = 0
            var skipped = 0
            for (change in page.changes) {
                when (applyChange(babyId, change, snapshot, fallbackTz, seen)) {
                    ChangeResult.UPSERTED -> upserts++
                    ChangeResult.REMOVED -> tombstones++
                    ChangeResult.SKIPPED -> skipped++
                }
            }
            if (snapshot && !page.hasMore) dropUnseen(babyId, seen)
            if (!snapshot || !page.hasMore) cursors.upsert(SyncCursorEntity(babyId, page.nextCursor, nowMillis))
            PullApplied(upserts, tombstones, skipped)
        }

    private enum class ChangeResult { UPSERTED, REMOVED, SKIPPED }

    private suspend fun applyChange(
        babyId: String, change: PullChangeDto, snapshot: Boolean, fallbackTz: String, seen: MutableSet<String>,
    ): ChangeResult = when {
        change.entityType == "BABY" -> if (change.op == "UPSERT") applyBaby(change) else ChangeResult.SKIPPED
        change.entityType !in CanonicalEntity.EVENT_TYPES -> ChangeResult.SKIPPED // SLEEP_PREFERENCES/PREDICTION: fora do escopo local
        change.op == "TOMBSTONE" -> removeFromServer(babyId, change.entityId, change.version)
        change.op == "UPSERT" -> upsertFromServer(babyId, change, snapshot, fallbackTz, seen)
        else -> ChangeResult.SKIPPED
    }

    private suspend fun upsertFromServer(
        babyId: String, change: PullChangeDto, snapshot: Boolean, fallbackTz: String, seen: MutableSet<String>,
    ): ChangeResult {
        seen += change.entityId
        val json = change.entity ?: return ChangeResult.SKIPPED
        val existing = events.get(change.entityId)
        if (existing != null && existing.babyId != babyId) return ChangeResult.SKIPPED
        val entity = CanonicalEntity.toEntity(change.entityType, json, babyId, existing?.tz ?: fallbackTz, existing)
            ?: return ChangeResult.SKIPPED
        if (mutations.forEntity(entity.id).isNotEmpty()) return ChangeResult.SKIPPED
        val newer = if (snapshot) entity.version != existing?.version else entity.version > (existing?.version ?: 0)
        if (existing != null && !newer) return ChangeResult.SKIPPED
        events.upsert(entity)
        return ChangeResult.UPSERTED
    }

    private suspend fun applyBaby(change: PullChangeDto): ChangeResult {
        val json = change.entity ?: return ChangeResult.SKIPPED
        val existing = babies.get(change.entityId) ?: return ChangeResult.SKIPPED // criação de bebê é online e pelo repositório de bebês
        val dto = runCatching { NinaJson.decodeFromJsonElement(BabyDto.serializer(), json) }.getOrNull() ?: return ChangeResult.SKIPPED
        if (dto.version <= existing.version) return ChangeResult.SKIPPED
        runCatching { babies.upsert(dto.toDomain().toEntity()) }.getOrElse { return ChangeResult.SKIPPED }
        return ChangeResult.UPSERTED
    }

    /** Tombstone do servidor: a exclusão vence qualquer edição local pendente (`DELETE_WINS`) e leva os despertares do sono junto. */
    private suspend fun removeFromServer(babyId: String, entityId: String, version: Int): ChangeResult {
        val existing = events.get(entityId) ?: return ChangeResult.SKIPPED
        if (existing.babyId != babyId || existing.version > version) return ChangeResult.SKIPPED
        discardEntity(entityId)
        return ChangeResult.REMOVED
    }

    private suspend fun dropUnseen(babyId: String, seen: Set<String>) {
        val stale = events.idsForBaby(babyId).filter { it !in seen && mutations.forEntity(it).isEmpty() }
        stale.chunked(SQLITE_CHUNK).forEach { events.deleteByIds(it) }
    }

    // ---- resultado de push ------------------------------------------------------------------------------------------
    /**
     * Estado canônico devolvido pelo servidor para [m] (ainda na fila). Sobrescreve o registro local, a menos que existam
     * **outras** mutações dele na fila (ver regra central). Sem `entity` num `DUPLICATE` ou em `DELETE_WINS`, o servidor
     * já não tem a entidade viva: ela sai daqui junto com as mutações dela.
     */
    suspend fun applyCanonical(m: QueuedMutation, result: MutationResultDto) = database.withTransaction {
        if (mutations.get(m.mutationId) == null) return@withTransaction // já tratada (reenvio): idempotente
        val json = result.entity
        if (json == null) {
            val gone = m.op != MutationOp.DELETE && (result.status == "DUPLICATE" || result.resolution == "DELETE_WINS")
            if (gone) discardEntity(m.entityId)
            return@withTransaction
        }
        if (m.op == MutationOp.DELETE || mutations.forEntity(m.entityId).any { it.mutationId != m.mutationId }) return@withTransaction
        val existing = events.get(m.entityId)
        val tz = existing?.tz ?: babies.get(m.babyId)?.timezone ?: "UTC"
        val entity = CanonicalEntity.toEntity(m.entityType.name, json, m.babyId, tz, existing)
        if (entity != null && entity.id == m.entityId) events.upsert(entity)
    }

    /** Remove a entidade e tudo o que a fila guarda dela (e, num sono, os despertares). */
    suspend fun discardEntity(entityId: String) {
        val existing = events.get(entityId)
        if (existing?.entityType == SyncEntityType.SLEEP_SESSION.name) {
            events.wakeEventsOf(entityId).forEach { discardEntity(it.id) }
        }
        mutations.deleteForEntity(entityId)
        events.hardDelete(entityId)
    }

    /** Acesso revogado (`403 ACCESS_REVOKED`): some tudo daquele bebê neste aparelho, inclusive a fila dele. */
    suspend fun purgeBaby(babyId: String) = database.withTransaction {
        events.deleteForBaby(babyId)
        mutations.deleteForBaby(babyId)
        cursors.delete(babyId)
        memberships.deleteForBaby(babyId)
        babies.delete(babyId)
    }

    companion object {
        private const val SQLITE_CHUNK = 500
    }
}
