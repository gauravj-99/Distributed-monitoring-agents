using Websitestatus;
using Websitestatus.Services;

var builder = Host.CreateApplicationBuilder(args);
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
builder.Services.AddHostedService<Worker>();
var host = builder.Build();
host.Run();
