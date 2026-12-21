using Freeside.Worker;

var builder = Host.CreateApplicationBuilder(args);
WorkerServices.Configure(builder.Services, builder.Configuration);
builder.Build().Run();

// Internal: the shared framework (through Freeside.Infrastructure) would otherwise make the
// top-level Program public, and test projects that reference both hosts would see two Programs.
internal sealed partial class Program;
