using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NostromoInfoPanel;

// Runs as a Windows service, or as a console program for testing. Takes no arguments.
var builder = Host.CreateApplicationBuilder();
builder.Services.AddWindowsService(o => o.ServiceName = "NostromoSensorService");
builder.Services.AddHostedService<CpuPipeServer>();
builder.Build().Run();
