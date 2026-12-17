using Microsoft.Extensions.Options;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api;

internal static class EnrollmentTokenCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1 ||
            !int.TryParse(args[0], out int lifetimeHours) ||
            lifetimeHours is < 1 or > 168)
        {
            Console.Error.WriteLine("Usage: Monitoring.Platform.Api issue-enrollment-token <hours: 1-168>");
            return 2;
        }

        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Services.Configure<PlatformOptions>(builder.Configuration.GetSection("Platform"));
        builder.Services.AddSingleton<IAgentRegistry, SqliteAgentRegistry>();
        await using var application = builder.Build();
        var registry = application.Services.GetRequiredService<IAgentRegistry>();
        await registry.InitializeAsync(CancellationToken.None);
        string token = await registry.IssueEnrollmentTokenAsync(
            TimeSpan.FromHours(lifetimeHours), CancellationToken.None);
        Console.WriteLine(token);
        return 0;
    }
}
