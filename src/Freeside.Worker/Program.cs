using Freeside.Core.Bitcoin;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payments.Btcpay;
using Freeside.Worker;

// `check-btcpay`: the read-only BTCPay connection check (#38), run in the worker's container,
// where the provisioning key and the Tor sidecar are. Exits 0 only if every check passed.
if (args.Length > 0 && args[0] == BtcpayConnectionCheck.CommandName)
{
    var check = Host.CreateApplicationBuilder(args[1..]);
    check.Services.AddBitcoinNetwork();
    check.Services.AddBtcpayConnectionCheck();
    using var checkHost = check.Build();
    return await checkHost.Services.GetRequiredService<BtcpayConnectionCheck>().RunAsync(Console.Out, CancellationToken.None).ConfigureAwait(false);
}

var builder = Host.CreateApplicationBuilder(args);
WorkerServices.Configure(builder.Services, builder.Configuration);
builder.Build().Run();
return 0;

// Internal: the shared framework (through Freeside.Infrastructure) would otherwise make the
// top-level Program public, and test projects that reference both hosts would see two Programs.
internal sealed partial class Program;
