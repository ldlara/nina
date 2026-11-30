using Microsoft.Extensions.Configuration;
using Nina.SharedKernel.Data;
using Npgsql;

namespace Nina.Privacy.Worker;

/// <summary>
/// Conexão do papel <c>nina_worker</c> (<c>ConnectionStrings:Worker</c>, login membro de <c>nina_worker</c>; nunca dono/superusuário). Sem a
/// string de conexão o worker fica desligado (<see cref="Configured"/> = false): os pedidos continuam registrados e serão atendidos por
/// qualquer instância que a tenha. Nenhuma transação define <c>nina.user_id</c>: o worker tem política RLS própria e os privilégios
/// (não a RLS) limitam o que ele faz; exclusões e anonimizações passam por funções definer.
/// </summary>
public sealed class WorkerDb : IDisposable
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly NinaDb? _db;

    public WorkerDb(IConfiguration configuration)
    {
        if (configuration.GetConnectionString("Worker") is { Length: > 0 } cs)
        {
            _dataSource = new NpgsqlDataSourceBuilder(cs).Build();
            _db = new NinaDb(_dataSource);
        }
    }

    public bool Configured => _db is not null;

    public Task<T> RunAsync<T>(Func<DbTx, Task<T>> work, CancellationToken cancellationToken) =>
        (_db ?? throw new InvalidOperationException("ConnectionStrings:Worker não configurada.")).InTransactionAsync(null, work, cancellationToken);

    public Task RunAsync(Func<DbTx, Task> work, CancellationToken cancellationToken) =>
        (_db ?? throw new InvalidOperationException("ConnectionStrings:Worker não configurada.")).InTransactionAsync(null, work, cancellationToken);

    public void Dispose() => _dataSource?.Dispose();
}
