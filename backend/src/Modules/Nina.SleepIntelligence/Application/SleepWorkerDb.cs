using Nina.SharedKernel.Data;
using Npgsql;

namespace Nina.SleepIntelligence;

/// <summary>
/// Acesso do contexto de SISTEMA: conexão do papel <c>nina_worker</c> (<c>ConnectionStrings:Worker</c>, um login membro de <c>nina_worker</c>; NOLOGIN na
/// migração). Criada sob demanda: o processo da API não precisa configurá-la, o do worker sim. Sem <c>nina.user_id</c>: o worker tem a política RLS
/// <c>worker_all</c> (USING true) e SELECT em todas as tabelas, exceto os segredos.
/// </summary>
internal sealed class SleepWorkerDb(IConfiguration configuration) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private NpgsqlDataSource? _dataSource;
    private NinaDb? _db;

    public NinaDb Database
    {
        get
        {
            lock (_gate)
            {
                if (_db is null)
                {
                    var cs = configuration.GetConnectionString(SleepIntelligenceOptions.WorkerConnectionName)
                             ?? throw new InvalidOperationException(
                                 "ConnectionStrings:Worker não configurada: o contexto de sistema do SleepIntelligence exige um login membro de nina_worker.");
                    _dataSource = new NpgsqlDataSourceBuilder(cs).Build();
                    _db = new NinaDb(_dataSource);
                }

                return _db;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }
}
