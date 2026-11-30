import Foundation

/// Entidade do servidor (`Event` do contrato ou `WakeEvent`) como vem em `push` (`entity`) e `pull` (`entity`).
/// Um único DTO tolerante: cada campo é lido de forma independente (valor de tipo inesperado vira `nil` em vez de
/// derrubar a resposta) e o tipo vem de `entity_type`, não de `event_type`. Decodificar sempre com `NinaJSON`
/// (chaves `snake_case` já convertidas).
public struct WireEntity: Decodable, Equatable, Sendable {
    public var id: UUID?
    public var babyId: UUID?
    public var version: Int?
    public var tz: String?
    public var createdAt: Date?
    public var updatedAt: Date?
    public var createdBy: UserRef?
    public var lastModifiedBy: UserRef?
    public var notes: String?
    // Sono
    public var sleepType: SleepType?
    public var startAt: Date?
    public var endAt: Date?
    public var methodOrPlace: String?
    public var nightAwakenings: Int?
    /// `source`: `TIMER|MANUAL` no sono, `MANUAL|INFERRED|IMPORT` no despertar (lido como texto).
    public var source: String?
    // Alimentação / bomba
    public var feedingType: FeedingType?
    public var side: BreastSide?
    public var volumeMl: Int?
    public var milkType: MilkType?
    // Fralda
    public var occurredAt: Date?
    public var diaperType: DiaperType?
    // Despertar
    public var sleepSessionId: UUID?
    public var startedAt: Date?
    public var endedAt: Date?

    private enum CodingKeys: String, CodingKey {
        case id, babyId, version, tz, createdAt, updatedAt, createdBy, lastModifiedBy, notes
        case sleepType, startAt, endAt, methodOrPlace, nightAwakenings, source
        case feedingType, side, volumeMl, milkType, occurredAt, diaperType
        case sleepSessionId, startedAt, endedAt
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        func lenient<T: Decodable>(_ key: CodingKeys) -> T? {
            (try? c.decodeIfPresent(T.self, forKey: key)) ?? nil
        }
        id = lenient(.id)
        babyId = lenient(.babyId)
        version = lenient(.version)
        tz = lenient(.tz)
        createdAt = lenient(.createdAt)
        updatedAt = lenient(.updatedAt)
        createdBy = lenient(.createdBy)
        lastModifiedBy = lenient(.lastModifiedBy)
        notes = lenient(.notes)
        sleepType = lenient(.sleepType)
        startAt = lenient(.startAt)
        endAt = lenient(.endAt)
        methodOrPlace = lenient(.methodOrPlace)
        nightAwakenings = lenient(.nightAwakenings)
        source = lenient(.source)
        feedingType = lenient(.feedingType)
        side = lenient(.side)
        volumeMl = lenient(.volumeMl)
        milkType = lenient(.milkType)
        occurredAt = lenient(.occurredAt)
        diaperType = lenient(.diaperType)
        sleepSessionId = lenient(.sleepSessionId)
        startedAt = lenient(.startedAt)
        endedAt = lenient(.endedAt)
    }

    // MARK: Tipo

    /// `SyncEntityType` do push → tipo local. Valor futuro (`.unknown`) → `nil`.
    public static func kind(of type: SyncEntityType) -> EventKind? {
        switch type {
        case .sleepSession: return .sleep
        case .feedingSession: return .feeding
        case .pumpingSession: return .pumping
        case .diaperEvent: return .diaper
        case .wakeEvent: return .wake
        case .unknown: return nil
        }
    }

    /// `PullEntityType` (texto). `BABY`, `SLEEP_PREFERENCES` e `SLEEP_PREDICTION` não são do tracking: `nil`.
    public static func kind(ofPullType raw: String) -> EventKind? {
        kind(of: SyncEntityType(rawValue: raw))
    }

    // MARK: Tradução

    /// Registro local sincronizado (`syncStatus = .synced`). `nil` se faltar algo obrigatório para o tipo.
    /// O despertar do contrato não tem `tz`, `created_by` nem `last_modified_by`: usa `"UTC"` (o fuso do despertar
    /// nunca é exibido; `TrackingState` mantém o fuso local quando o registro já existe).
    public func toTrackedEvent(kind: EventKind) -> TrackedEvent? {
        guard let id, let babyId, let version else { return nil }
        let stamp = updatedAt ?? createdAt
        guard let start = start(for: kind), let stamp else { return nil }
        var event = TrackedEvent(id: id, babyId: babyId, kind: kind, version: version, tz: tz ?? "UTC",
                                 startAt: start, createdAt: createdAt ?? stamp, updatedAt: stamp,
                                 createdBy: createdBy, lastModifiedBy: lastModifiedBy, syncStatus: .synced)
        switch kind {
        case .sleep:
            guard let sleepType, tz != nil else { return nil }
            event.endAt = endAt
            event.sleepType = sleepType
            event.sleepSource = source.map { SleepSource(rawValue: $0) } ?? .manual
            event.methodOrPlace = methodOrPlace
            event.notes = notes
            event.nightAwakenings = nightAwakenings
        case .feeding:
            guard let feedingType, tz != nil else { return nil }
            event.endAt = endAt
            event.feedingType = feedingType
            event.side = side
            event.volumeMl = volumeMl
            event.milkType = milkType
            event.notes = notes
        case .pumping:
            guard tz != nil else { return nil }
            event.endAt = endAt
            event.volumeMl = volumeMl
            event.side = side
        case .diaper:
            guard let diaperType, tz != nil else { return nil }
            event.diaperType = diaperType
            event.notes = notes
        case .wake:
            guard let sleepSessionId, let endedAt else { return nil }
            event.sleepSessionId = sleepSessionId
            event.endAt = endedAt
            event.wakeSource = source.map { WakeSource(rawValue: $0) } ?? .manual
        }
        return event
    }

    private func start(for kind: EventKind) -> Date? {
        switch kind {
        case .sleep, .feeding, .pumping: return startAt
        case .diaper: return occurredAt
        case .wake: return startedAt
        }
    }
}
