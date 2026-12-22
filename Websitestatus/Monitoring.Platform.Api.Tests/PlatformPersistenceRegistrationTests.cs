using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Platform.Api.Services;
using Xunit;

public sealed class PlatformPersistenceRegistrationTests
{
    [Fact]
    public void SqlServerIsDefaultProviderAndRegistersBothSqlServerStores()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:SqlServerConnectionString"] = "Server=localhost;Database=Monitoring;Integrated Security=true;TrustServerCertificate=true",
                ["Platform:CredentialDerivationKey"] = Convert.ToBase64String(new byte[32])
            })
            .Build();
        using ServiceProvider provider = CreateProvider(configuration);

        Assert.IsType<SqlServerAgentRegistry>(provider.GetRequiredService<IAgentRegistry>());
        Assert.IsType<SqlServerTelemetryStore>(provider.GetRequiredService<ITelemetryStore>());
    }

    [Fact]
    public void SqliteCanBeSelectedForLocalDevelopmentAndTests()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:DatabaseProvider"] = "Sqlite",
                ["Platform:DatabasePath"] = "provider-registration-test.db",
                ["Platform:CredentialDerivationKey"] = Convert.ToBase64String(new byte[32])
            })
            .Build();
        using ServiceProvider provider = CreateProvider(configuration);

        Assert.IsType<SqliteAgentRegistry>(provider.GetRequiredService<IAgentRegistry>());
        Assert.IsType<SqliteTelemetryStore>(provider.GetRequiredService<ITelemetryStore>());
    }

    [Fact]
    public void UnknownDatabaseProviderIsRejected()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:DatabaseProvider"] = "Postgres"
            })
            .Build();
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() =>
            services.AddPlatformPersistence(configuration));
    }

    private static ServiceProvider CreateProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.Configure<PlatformOptions>(configuration.GetSection("Platform"));
        services.AddPlatformPersistence(configuration);
        return services.BuildServiceProvider();
    }
}
