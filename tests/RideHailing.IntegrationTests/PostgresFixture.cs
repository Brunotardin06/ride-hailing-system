using DriverService.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Testcontainers.PostgreSql;

namespace RideHailing.IntegrationTests;

/// <summary>
/// One PostgreSQL container for the whole test class. Every test gets its own fresh "drivers" database
/// (all migrations applied, demo drivers seeded: Emma and Lucas Available), so tests never share state.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine") // same image as docker-compose.yml
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>Creates a new database with the DriverService schema and returns its connection string.</summary>
    public async Task<string> CreateDriverDatabaseAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = $"drivers_{Guid.NewGuid():N}",
            MaxPoolSize = 100, // the tests open many connections at once
        }.ConnectionString;

        await using var db = CreateContext(connectionString);
        await db.Database.MigrateAsync(); // creates the database, then applies every migration (like DriverService on startup)
        return connectionString;
    }

    public static DriverDbContext CreateContext(string connectionString, IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<DriverDbContext>().UseNpgsql(connectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new DriverDbContext(options.Options);
    }
}
