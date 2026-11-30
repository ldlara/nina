import Foundation

/// Formato de rede do `POST /sync/push` (openapi v1.0.1). A Onda 5 só precisa enviar o corpo e passar a resposta
/// para `TrackingStore.apply`; tudo aqui é puro e testável sem rede.
public enum SyncWire {
    public static let maxMutationsPerPush = 100

    /// Corpo do push. Ordem = ordem da fila. Os horários vão em segundos (RFC 3339 UTC) e as chaves são as do contrato.
    public static func pushBody(deviceId: UUID, mutations: [QueuedMutation]) throws -> Data {
        let items: [JSONValue] = mutations.map { mutation in
            var object: [String: JSONValue] = [
                "mutation_id": .string(mutation.mutationId.uuidString.lowercased()),
                "op": .string(mutation.op.rawValue),
                "entity_type": .string(mutation.entityType.rawValue),
                "entity_id": .string(mutation.entityId.uuidString.lowercased()),
                "baby_id": .string(mutation.babyId.uuidString.lowercased()),
                "base_version": .int(mutation.baseVersion),
                "client_created_at": .instant(mutation.clientCreatedAt)
            ]
            if let data = mutation.data { object["data"] = data }
            return .object(object)
        }
        let body: JSONValue = .object([
            "device_id": .string(deviceId.uuidString.lowercased()),
            "mutations": .array(items)
        ])
        return try NinaStorageJSON.makeEncoder().encode(body)
    }
}

public struct FieldConflict: Decodable, Equatable, Sendable {
    public var field: String
    public var kept: String
}

public struct PushWarning: Decodable, Equatable, Sendable {
    public var code: String
    public var relatedEntityIds: [UUID]?
    public var skewSeconds: Int?
    public var toleranceSeconds: Int?
}

/// Resultado por mutação. `entity` é o estado canônico (presente em `DUPLICATE` e quando há resolução), usado para
/// reconciliar o registro local sem novo pull.
public struct PushMutationResult: Decodable, Equatable, Sendable {
    public var mutationId: UUID
    public var status: PushStatus
    public var entityType: SyncEntityType?
    public var entityId: UUID?
    public var serverReceivedAt: Date?
    public var version: Int?
    public var resolution: SyncResolution?
    public var conflicts: [FieldConflict]?
    public var warnings: [PushWarning]?
    public var retryable: Bool?
    public var problem: Problem?
    public var entity: WireEntity?

    private enum CodingKeys: String, CodingKey {
        case mutationId, status, entityType, entityId, serverReceivedAt, version, resolution, conflicts, warnings
        case retryable, problem, entity
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        mutationId = try c.decode(UUID.self, forKey: .mutationId)
        status = try c.decode(PushStatus.self, forKey: .status)
        entityType = try c.decodeIfPresent(SyncEntityType.self, forKey: .entityType)
        entityId = try c.decodeIfPresent(UUID.self, forKey: .entityId)
        serverReceivedAt = try c.decodeIfPresent(Date.self, forKey: .serverReceivedAt)
        version = try c.decodeIfPresent(Int.self, forKey: .version)
        resolution = try c.decodeIfPresent(SyncResolution.self, forKey: .resolution)
        conflicts = try c.decodeIfPresent([FieldConflict].self, forKey: .conflicts)
        warnings = try c.decodeIfPresent([PushWarning].self, forKey: .warnings)
        retryable = try c.decodeIfPresent(Bool.self, forKey: .retryable)
        problem = try c.decodeIfPresent(Problem.self, forKey: .problem)
        // Entidade ilegível não derruba o lote inteiro: a reconciliação cai para o próximo pull.
        entity = (try? c.decodeIfPresent(WireEntity.self, forKey: .entity)) ?? nil
    }

    public func itemResult(retryAfter: TimeInterval? = nil) -> PushItemResult {
        let kind = entityType.flatMap { WireEntity.kind(of: $0) }
        return PushItemResult(mutationId: mutationId, status: status, version: version, retryable: retryable,
                              problemCode: problem?.code,
                              retryAfter: retryAfter ?? problem?.retryAfterSeconds.map { TimeInterval($0) },
                              resolution: resolution,
                              entity: kind.flatMap { entity?.toTrackedEvent(kind: $0) })
    }

    /// `CLIENT_CLOCK_SKEW`: o app deve avisar o usuário para corrigir o relógio (UX 4.13).
    public var hasClockSkewWarning: Bool { warnings?.contains { $0.code == "CLIENT_CLOCK_SKEW" } ?? false }
}

public struct PushResponse: Decodable, Equatable, Sendable {
    public var serverTime: Date
    public var results: [PushMutationResult]
}

// MARK: Pull

/// Mudança do feed de `GET /sync/pull` (`PullChange`). `op` e `entity_type` ficam como texto: valor futuro é
/// ignorado (o cursor avança mesmo assim), nunca derruba a página.
public struct PullChange: Decodable, Equatable, Sendable {
    public var op: String
    public var entityType: String
    public var entityId: UUID
    public var version: Int
    public var entity: WireEntity?
    public var deletedAt: Date?

    private enum CodingKeys: String, CodingKey {
        case op, entityType, entityId, version, entity, deletedAt
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        op = try c.decode(String.self, forKey: .op)
        entityType = try c.decode(String.self, forKey: .entityType)
        entityId = try c.decode(UUID.self, forKey: .entityId)
        version = try c.decode(Int.self, forKey: .version)
        entity = (try? c.decodeIfPresent(WireEntity.self, forKey: .entity)) ?? nil
        deletedAt = try c.decodeIfPresent(Date.self, forKey: .deletedAt)
    }

    /// Tradução para o modelo local. `nil` = não é do tracking (`BABY`, `SLEEP_PREFERENCES`, `SLEEP_PREDICTION`),
    /// op/tipo desconhecido, ou `UPSERT` sem entidade legível.
    public var pulledChange: PulledChange? {
        guard let kind = WireEntity.kind(ofPullType: entityType) else { return nil }
        switch op {
        case "UPSERT":
            guard let event = entity?.toTrackedEvent(kind: kind) else { return nil }
            return PulledChange(entityId: entityId, version: version, event: event)
        case "TOMBSTONE":
            return PulledChange(entityId: entityId, version: version, event: nil)
        default:
            return nil
        }
    }
}

public struct PullResponse: Decodable, Equatable, Sendable {
    /// `SNAPSHOT` ou `DELTA`.
    public var mode: String
    public var babyId: UUID
    public var changes: [PullChange]
    public var hasMore: Bool
    /// Cursor **opaco**: só guardado e devolvido, nunca interpretado nem comparado.
    public var nextCursor: String
    public var serverTime: Date
}
