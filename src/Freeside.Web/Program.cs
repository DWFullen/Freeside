using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Database;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Payments;
using Freeside.Web.Payments;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBitcoinNetwork();
builder.Services.AddFreesideDatabase();
builder.Services.AddFreesidePayments(builder.Configuration);
builder.Services.AddFreesideFees(builder.Configuration);

// Writers only (the inbox for webhooks). The worker runs the queue processors.
builder.Services.AddFreesideMessaging();
builder.Services.AddFreesidePaymentRails();
builder.Services.AddRazorPages();
builder.Services.AddHealthChecks();

var app = builder.Build();

// Liveness only. Readiness checks (database, BTCPay) arrive with those dependencies.
app.MapHealthChecks("/healthz");
app.MapBtcpayWebhooks();
app.MapRazorPages();

app.Run();
