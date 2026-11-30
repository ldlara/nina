package app.nina.data.remote.dto

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject

/*
 * Modelos de `POST /sync/push` e `GET /sync/pull` (openapi v1.0.1). O corpo do push é montado por
 * [app.nina.data.sync.MutationWire]; aqui só a resposta. Campos textuais (`status`, `resolution`, `op`) ficam como
 * `String` de propósito: valores novos do servidor nunca podem derrubar o parse (ADR-0009, enums extensíveis).
 */

@Serializable
data class FieldConflictDto(val field: String, val kept: String? = null)

@Serializable
data class PushWarningDto(
    val code: String,
    @SerialName("skew_seconds") val skewSeconds: Long? = null,
    @SerialName("tolerance_seconds") val toleranceSeconds: Long? = null,
)

@Serializable
data class MutationResultDto(
    @SerialName("mutation_id") val mutationId: String,
    /** `APPLIED`, `DUPLICATE` ou `REJECTED`. */
    val status: String,
    @SerialName("entity_type") val entityType: String? = null,
    @SerialName("entity_id") val entityId: String? = null,
    val version: Int? = null,
    /** `NONE`, `MERGED`, `LWW_CLIENT_WON`, `LWW_SERVER_WON`, `DELETE_WINS` ou `KEPT_BOTH`. */
    val resolution: String? = null,
    val conflicts: List<FieldConflictDto> = emptyList(),
    val warnings: List<PushWarningDto> = emptyList(),
    /** Estado canônico (`Event` ou `WakeEvent`); `null` quando a entidade foi removida. */
    val entity: JsonObject? = null,
    val retryable: Boolean? = null,
    val problem: ProblemDto? = null,
)

@Serializable
data class PushResponseDto(
    @SerialName("server_time") val serverTime: String? = null,
    val results: List<MutationResultDto> = emptyList(),
)

@Serializable
data class PullChangeDto(
    /** `UPSERT` ou `TOMBSTONE`. */
    val op: String,
    @SerialName("entity_type") val entityType: String,
    @SerialName("entity_id") val entityId: String,
    val version: Int = 0,
    val entity: JsonObject? = null,
    @SerialName("deleted_at") val deletedAt: String? = null,
)

@Serializable
data class PullResponseDto(
    /** `SNAPSHOT` ou `DELTA`. */
    val mode: String,
    @SerialName("baby_id") val babyId: String,
    val changes: List<PullChangeDto> = emptyList(),
    @SerialName("has_more") val hasMore: Boolean = false,
    @SerialName("next_cursor") val nextCursor: String,
    @SerialName("server_time") val serverTime: String? = null,
)
