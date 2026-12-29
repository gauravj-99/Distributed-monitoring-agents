using Monitoring.Platform.Api;
using Monitoring.Platform.Api.Endpoints;
using Monitoring.Platform.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Text.Json.Serialization;

if (args.Length > 0 && args[0] == "issue-enrollment-token")
{
    return await EnrollmentTokenCommand.RunAsync(args[1..]);
}

var builder = WebApplication.CreateBuilder(args);
MonitoringAuthenticationOptions authenticationOptions =
    builder.Configuration.GetSection("Authentication").Get<MonitoringAuthenticationOptions>() ?? new();
bool hasAuthority = !string.IsNullOrWhiteSpace(authenticationOptions.Authority);
bool hasAudience = !string.IsNullOrWhiteSpace(authenticationOptions.Audience);
if (hasAuthority != hasAudience)
{
    throw new InvalidOperationException(
        "Authentication:Authority and Authentication:Audience must both be configured to enable dashboard authentication.");
}

bool dashboardAuthenticationEnabled = hasAuthority && hasAudience;
if (dashboardAuthenticationEnabled && string.IsNullOrWhiteSpace(authenticationOptions.RequiredScope))
{
    throw new InvalidOperationException(
        "Authentication:RequiredScope must be configured when dashboard authentication is enabled.");
}

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<PlatformOptions>(builder.Configuration.GetSection("Platform"));
builder.Services.Configure<MonitoringAuthenticationOptions>(
    builder.Configuration.GetSection("Authentication"));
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
if (dashboardAuthenticationEnabled)
{
    string[] allowedOrigins = builder.Configuration
        .GetSection("Dashboard:AllowedOrigins")
        .Get<string[]>() ?? [];
    if (allowedOrigins.Length == 0 && builder.Environment.IsDevelopment())
    {
        allowedOrigins = ["http://localhost:4200", "https://localhost:4200"];
    }

    if (allowedOrigins.Length == 0)
    {
        throw new InvalidOperationException(
            "Configure Dashboard:AllowedOrigins before enabling dashboard authentication.");
    }

    builder.Services.AddCors(options => options.AddPolicy(
        "Dashboard",
        policy => policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));
    builder.Services.AddSignalR()
        .AddJsonProtocol(options =>
            options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = authenticationOptions.Authority;
            options.Audience = authenticationOptions.Audience;
            options.RequireHttpsMetadata = true;
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/hubs/monitoring") &&
                        context.Request.Query.TryGetValue("access_token", out var accessToken))
                    {
                        context.Token = accessToken;
                    }

                    return Task.CompletedTask;
                }
            };
        });
    builder.Services.AddAuthorization(options => options.AddPolicy(
        "DashboardUser",
        policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.Claims
                .Where(claim => claim.Type is "scp" or "scope")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(authenticationOptions.RequiredScope, StringComparer.Ordinal))));
    builder.Services.AddHostedService<TelemetrySignalRPublisher>();
    builder.Services.AddHostedService<AlertSignalRPublisher>();
}

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (dashboardAuthenticationEnabled)
{
    app.UseCors("Dashboard");
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/hubs/monitoring") &&
            !context.Request.IsHttps)
        {
            await Results.Problem(
                title: "HTTPS is required",
                detail: "SignalR dashboard connections are accepted only over HTTPS.",
                statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(context);
            return;
        }

        await next();
    });
    app.UseAuthentication();
    app.UseAuthorization();
}
else
{
    app.Logger.LogWarning(
        "Dashboard OIDC authentication and SignalR are disabled. Configure Authentication:Authority and Authentication:Audience to enable them.");
}
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapAgentRegistration();
app.MapAlertManagement();
app.MapPlatformQueries();
if (dashboardAuthenticationEnabled)
{
    app.MapHub<MonitoringHub>("/hubs/monitoring")
        .RequireAuthorization("DashboardUser");
}
await app.Services.GetRequiredService<IAgentRegistry>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.Services.GetRequiredService<ITelemetryStore>().InitializeAsync(app.Lifetime.ApplicationStopping);
await app.RunAsync();
return 0;
