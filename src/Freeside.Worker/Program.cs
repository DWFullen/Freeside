using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Database;
using Freeside.Infrastructure.Observability;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Worker;

// `check-btcpay`: the read-only BTCPay connection check (#38), run in the worker's container,
// where the provisioning key and the Tor sidecar are. Exits 0 only if every check passed.
if (args.Length > 0 && args[0] == BtcpayConnectionCheck.CommandName)
{
    var check = Host.CreateApplicationBuilder(args[1..]);
    check.Logging.AddFreesideLogging();
    check.Services.AddBitcoinNetwork();
    check.Services.AddBtcpayConnectionCheck();
    using var checkHost = check.Build();
    return await checkHost.Services.GetRequiredService<BtcpayConnectionCheck>().RunAsync(Console.Out, CancellationToken.None).ConfigureAwait(false);
}

// `migrate`: database roles and EF Core migrations (#40), run as a Container Apps job under the
// migrator identity. The web and worker hosts never migrate.
if (args.Length > 0 && args[0] == DatabaseMigrator.CommandName)
{
    var migrate = Host.CreateApplicationBuilder(args[1..]);
    migrate.Logging.AddFreesideLogging();
    migrate.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
    migrate.Services.AddBitcoinNetwork();
    migrate.Services.AddFreesideDatabase();
    migrate.Services.AddOptions<MigrationOptions>().BindConfiguration(MigrationOptions.SectionName);
    migrate.Services.AddSingleton<DatabaseMigrator>();
    using var migrateHost = migrate.Build();
    return await migrateHost.Services.GetRequiredService<DatabaseMigrator>().RunAsync(Console.Out, CancellationToken.None).ConfigureAwait(false);
}

// `check-restore`: the database restore drill's check (#124), run as the migrate job against the
// live database and a restored copy. Exits 0 only if they match at the restore point.
if (args.Length > 0 && args[0] == RestoreCheck.CommandName)
{
    var restore = Host.CreateApplicationBuilder(args[1..]);
    restore.Logging.AddFreesideLogging();
    restore.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
    restore.Services.AddBitcoinNetwork();
    restore.Services.AddFreesideDatabase();
    restore.Services.AddOptions<RestoreCheckOptions>().BindConfiguration(RestoreCheckOptions.SectionName);
    restore.Services.AddSingleton<RestoreCheck>();
    using var restoreHost = restore.Build();
    return await restoreHost.Services.GetRequiredService<RestoreCheck>().RunAsync(Console.Out, CancellationToken.None).ConfigureAwait(false);
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddFreesideLogging();
WorkerServices.Configure(builder.Services, builder.Configuration);
builder.Build().Run();
return 0;

// Internal: the shared framework (through Freeside.Infrastructure) would otherwise make the
// top-level Program public, and test projects that reference both hosts would see two Programs.
internal sealed partial class Program;
