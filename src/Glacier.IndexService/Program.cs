using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// M0 host only: no registration, volume access, network or pipe listener.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Services.AddWindowsService(options => options.ServiceName = "Glacier Index Service");
using var host = builder.Build();
await host.RunAsync();
