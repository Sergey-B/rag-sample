using System.Diagnostics;
using Npgsql;
using Pgvector.Npgsql;
using Testcontainers.PostgreSql;

namespace RagSample.Tests;

/// <summary>Lazily detects Docker so integration tests can skip instead of failing.</summary>
internal static class DockerGuard
{
    private static readonly Lazy<bool> AvailableLazy = new(() =>
    {
        try
        {
            using var process = Process.Start(
                new ProcessStartInfo("docker", "info")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            )!;
            process.WaitForExit(15_000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    });

    public static bool Available => AvailableLazy.Value;
}

/// <summary>
/// Single pgvector container shared by all integration tests in the collection;
/// started lazily so that skipped tests do not pay for it.
/// </summary>
public sealed class PgContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(
            "pgvector/pgvector:pg17"
        )
        .Build();

    private NpgsqlDataSource? _dataSource;
    private Task? _startTask;

    public NpgsqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("Container has not been started");

    /// <summary>
    /// The container's full connection string (NpgsqlDataSource.ConnectionString
    /// masks the password, so WebApplicationFactory hosts need this instead).
    /// </summary>
    public string ConnectionString => _container.GetConnectionString();

    public Task EnsureStartedAsync() => _startTask ??= StartAsync();

    private async Task StartAsync()
    {
        await _container.StartAsync();

        // Bootstrap the extension on a raw connection BEFORE building the
        // NpgsqlDataSource: the data source caches database type info on its
        // first connection, and 'vector' must already exist by then.
        await using var bootstrap = new NpgsqlConnection(_container.GetConnectionString());
        await bootstrap.OpenAsync();
        await new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector", bootstrap).ExecuteNonQueryAsync();

        var builder = new NpgsqlDataSourceBuilder(_container.GetConnectionString());
        builder.UseVector();
        _dataSource = builder.Build();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

[CollectionDefinition("PgVector")]
public class PgVectorCollection : ICollectionFixture<PgContainerFixture> { }
