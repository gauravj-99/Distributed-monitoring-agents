using Websitestatus;
using Websitestatus.Services;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddOptions<AgentRegistrationOptions>()
    .BindConfiguration("Registration")
    .Validate(options =>
            Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment),
        "Registration:BaseUrl must be an absolute HTTPS URL without embedded credentials or query values.")
    .ValidateOnStart();
builder.Services.AddHttpClient("agent-registration")
    .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(options => options.ServiceName = "Monitoring.Agent");
}
else if (OperatingSystem.IsLinux())
{
    builder.Services.AddSystemd();
}

builder.Services.AddSingleton<CpuMonitoringService>();
builder.Services.AddSingleton<MemoryMonitoringService>();
builder.Services.AddSingleton<DiskMonitoringService>();
builder.Services.AddSingleton<NetworkMonitoringService>();
builder.Services.AddSingleton<MachineMonitoringService>();
builder.Services.AddSingleton<HealthService>();
builder.Services.AddSingleton<TelemetryUdpSender>();
builder.Services.AddSingleton<IAgentCredentialStore, AgentCredentialStore>();
builder.Services.AddSingleton<AgentRegistrationState>();
builder.Services.AddSingleton<AgentRegistrationService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<AgentRegistrationService>());
builder.Services.AddHostedService<Worker>();
var host = builder.Build();
host.Run();
