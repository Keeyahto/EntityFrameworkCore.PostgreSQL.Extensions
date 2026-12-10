using EntityFrameworkCore.PostgreSQL.Extensions;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace EntityFrameworkCore.PostgreSQL.Extensions.Tests.Infrastructure;

[CollectionDefinition("PostgreSQL integration", DisableParallelization = true)]
public sealed class PostgreSqlCollection : ICollectionFixture<PostgreSqlFixture>
{
    public const string Name = "PostgreSQL integration";
}

/// <summary>
/// Owns one isolated PostgreSQL instance for real-provider tests.
/// </summary>
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private static readonly PostgreSqlTestTarget Target = PostgreSqlTestTarget.Current;

    public static string ImageReference => Target.ImageReference;

    public Version ExpectedServerVersion => Target.ServerVersion;
    private static string? _observedServerVersion;

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(ImageReference)
        .WithDatabase("pgext_tests")
        .WithUsername("pgext_tests")
        .WithPassword($"poc-{Guid.NewGuid():N}-{Guid.NewGuid():N}")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public static string ObservedServerVersion => _observedServerVersion ?? "not-observed";

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _observedServerVersion = await Target.VerifyServerAsync(ConnectionString);
        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }

    public ProbeContext CreateContext(bool enableExtensions = false)
    {
        var options = new DbContextOptionsBuilder<ProbeContext>().UseProviderTestWarnings()
            .UseNpgsql(ConnectionString, npgsql =>
            {
                if (enableExtensions)
                {
                    npgsql.UsePostgreSqlExtensions();
                }
            })
            .Options;

        return new ProbeContext(options);
    }

    public async Task ResetAsync()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync("TRUNCATE TABLE \"Children\", \"Rows\", \"Peers\", \"UuidRows\", \"CompositeUuidRows\"");
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }
}
