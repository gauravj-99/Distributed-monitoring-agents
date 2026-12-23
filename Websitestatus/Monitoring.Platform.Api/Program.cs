using Monitoring.Platform.Api;
using Monitoring.Platform.Api.Endpoints;
using Monitoring.Platform.Api.Services;
using System.Text.Json.Serialization;

if (args.Length > 0 && args[0] == "issue-enrollment-token")
{
    return await EnrollmentTokenCommand.RunAsync(args[1..]);
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<PlatformOptions>(builder.Configuration.GetSection("Platform"));
builder.Services.AddPlatformPersistence(builder.Configuration);
builder.Services.AddSingleton<IPlatformReadStore>(provider =>
    provider.GetRequiredService<ITelemetryStore>());
builder.Services.AddSingleton<IPlatformQueryService, PlatformQueryService>();
builder.Services.AddSingleton<IAlertManagementStore>(provider =>
    provider.GetRequiredService<ITelemetryStore>() as IAlertManagementStore
    ?? throw new InvalidOperationException("The selected persistence provider does not support alert management."));
builder.Services.AddSingleton(provider =>
    new TelemetryProcessingQueue(
        provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PlatformOptions>>()
            .Value.TelemetryQueueCapacity));
builder.Services.AddSingleton(provider =>
    new TelemetryEventPublisher(
        provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PlatformOptions>>()
            .Value.TelemetryEventQueueCapacity));
builder.Services.AddSingleton<LatestTelemetryState>();
builder.Services.AddHostedService<TelemetryProcessingService>();
builder.Services.AddHostedService<TelemetryUdpCollector>();
builder.Services.AddHostedService<HeartbeatDetectionService>();

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapAgentRegistration();
app.MapAlertManagement();
app.MapPlatformQueries();
await app.Services.GetRequiredService<IAgentRegistry>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.Services.GetRequiredService<ITelemetryStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.RunAsync();
return 0;
