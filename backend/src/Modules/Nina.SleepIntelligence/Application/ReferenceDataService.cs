using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nina.SharedKernel.Data;
using Npgsql;

namespace Nina.SleepIntelligence;

/// <summary>Resposta de <c>GET /reference-data</c> já serializada, com o <c>ETag</c> (hash do conteúdo: muda sempre que qualquer valor publicado muda).</summary>
internal sealed record ReferenceDataDocument(JsonObject Body, string ETag);

/// <summary>
/// <c>GET /reference-data</c> (contrato v1.0.1): catálogos, políticas e limites vindos de <c>app_parameter</c> (ADR-0005), nunca de código. O valor
/// publicado é sempre o EFETIVO: onde o módulo dono lê o parâmetro do banco, a mesma chave e o mesmo padrão; onde o dono lê a configuração do
/// processo (<c>Identity:*</c>, <c>Family:*</c>, <c>Tracking:*</c>, <c>Jwt:*</c>), a mesma seção e o mesmo padrão, para o cliente nunca ver um limite que o servidor não aplica.
/// </summary>
internal sealed class ReferenceDataService(NinaDb db, IConfiguration configuration)
{
    internal const string DefaultVersion = "2026.10.1";

    // Os padrões espelham o que cada módulo aplica quando a chave não existe no banco (PushService, AggregatesService, PushRequestParser, options).
    private static readonly string[] DiaperTypes = ["WET", "DIRTY", "MIXED", "DRY", "UNSPECIFIED"];
    private static readonly string[] FeedingTypes = ["BREASTFEEDING", "BOTTLE", "SOLID", "OTHER"];
    private static readonly string[] MilkTypes = ["BREAST_MILK", "FORMULA", "MIXED", "OTHER", "UNSPECIFIED"];
    private static readonly string[] SleepMethods = ["CRIB", "LAP", "STROLLER"];

    private static readonly string[] ParameterPrefixes = ["limits.%", "reference.%", "sleep.%", "age.%", "privacy.%", "invites.%", "sync.%"];

    public async Task<ReferenceDataDocument> GetAsync(CancellationToken ct)
    {
        var parameters = await db.InTransactionAsync(null, LoadParametersAsync, ct);
        var body = Build(parameters);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()));
        return new ReferenceDataDocument(body, "\"" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant() + "\"");
    }

    private static async Task<Dictionary<string, JsonNode?>> LoadParametersAsync(DbTx tx)
    {
        var rows = await tx.QueryAsync(
            "SELECT param_key, value::text FROM nina.app_parameter WHERE param_key LIKE ANY (@prefixes)",
            r => (Key: r.GetString(0), Json: r.GetString(1)),
            new NpgsqlParameter("prefixes", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = ParameterPrefixes,
            });
        return rows.ToDictionary(r => r.Key, r => JsonNode.Parse(r.Json), StringComparer.Ordinal);
    }

    private JsonObject Build(Dictionary<string, JsonNode?> p) => new()
    {
        ["version"] = Text(p, "reference.version", DefaultVersion),
        ["diaper_types"] = Catalog(p, "reference.diaper_types", DiaperTypes),
        ["feeding_types"] = Catalog(p, "reference.feeding_types", FeedingTypes),
        ["milk_types"] = Catalog(p, "reference.milk_types", MilkTypes),
        ["sleep_methods"] = Catalog(p, "reference.sleep_methods", SleepMethods),
        ["policies"] = Policies(p),
        ["limits"] = Limits(p),
    };

    private static JsonObject Policies(Dictionary<string, JsonNode?> p) => new()
    {
        ["sleep_overlap_policy"] = Text(p, "sleep.overlap_policy", "ACCEPT_AND_WARN"),
        ["account_deletion_policy"] = Text(p, "privacy.owner_deletion_policy", "CASCADE"),
        ["deletion_grace_days"] = Int(p, "privacy.deletion_grace_days", 7),
        ["corrected_age_max_months"] = Int(p, "age.corrected_window_months", 24),
        ["privacy_request_sla_days"] = Int(p, "privacy.request_response_days", 15),
        ["privacy_request_ack_hours"] = Int(p, "privacy.request_ack_hours", 48),
    };

    private JsonObject Limits(Dictionary<string, JsonNode?> p) => new()
    {
        ["night_awakenings_min_session_minutes"] = Int(p, "sleep.night_awakenings.min_session_minutes", 240),
        ["bottle_volume_ml_max"] = Int(p, "limits.bottle_volume_ml_max", 5000),
        ["pumping_volume_ml_max"] = Int(p, "limits.pumping_volume_ml_max", 5000),
        // Constantes que o servidor aplica sem parâmetro (contrato 1.0.1: texto 500; push 100 mutações e 256 KiB).
        ["notes_max_length"] = 500,
        ["sync_max_mutations_per_push"] = 100,
        ["sync_max_payload_bytes"] = 262144,
        ["sync_max_events_per_baby_per_day"] = Int(p, "limits.sync_max_events_per_baby_per_day", Config("Tracking:DefaultMaxEventsPerBabyPerDay", 20_000)),
        ["sync_max_entities_per_baby"] = Int(p, "limits.sync_max_entities_per_baby", Config("Tracking:DefaultMaxEntitiesPerBaby", 250_000)),
        ["sync_max_clock_skew_seconds"] = Int(p, "limits.sync_max_clock_skew_seconds", 86400),
        // Fora do contrato 1.0.1 (limits não fecha propriedades): parâmetro de AggregatesService, útil ao cliente para explicar "dados insuficientes".
        ["aggregates_min_days_required"] = Int(p, "limits.aggregates_min_days_required", 3),
        ["password_min_length"] = Config("Identity:PasswordMinLength", 10),
        ["password_max_length"] = Config("Identity:PasswordMaxLength", 128),
        ["reauth_token_ttl_seconds"] = Math.Clamp(Config("Jwt:ReauthTokenSeconds", 300), 1, 300),
        ["invitations_max_per_owner_per_day"] = Int(p, "invites.max_per_day", 20),
        ["sync_tombstone_retention_days"] = Int(p, "sync.tombstone_retention_days", 90),
        ["invitation_ttl_days"] = Config("Family:InvitationTtlDays", 7),
    };

    private int Config(string key, int fallback) =>
        int.TryParse(configuration[key], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static int Int(Dictionary<string, JsonNode?> p, string key, int fallback) =>
        p.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<int>(out var value) ? value : fallback;

    private static string Text(Dictionary<string, JsonNode?> p, string key, string fallback) =>
        p.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var value) && !string.IsNullOrEmpty(value) ? value : fallback;

    /// <summary>Catálogo = lista não vazia de textos; qualquer outra forma (edição fora do trigger de validação) cai no padrão em vez de quebrar o cliente.</summary>
    private static JsonArray Catalog(Dictionary<string, JsonNode?> p, string key, string[] fallback)
    {
        if (p.TryGetValue(key, out var node) && node is JsonArray { Count: > 0 } array
            && array.All(i => i is JsonValue v && v.GetValueKind() == JsonValueKind.String))
        {
            return new JsonArray([.. array.Select(i => (JsonNode?)JsonValue.Create(i!.GetValue<string>()))]);
        }

        return new JsonArray([.. fallback.Select(s => (JsonNode?)JsonValue.Create(s))]);
    }
}
