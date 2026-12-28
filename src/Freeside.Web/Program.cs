using Freeside.Core.Bitcoin;
using Freeside.Core.Payments;
using Freeside.Infrastructure.Accounts;
using Freeside.Infrastructure.Artifacts;
using Freeside.Infrastructure.Database;
using Freeside.Infrastructure.Geo;
using Freeside.Infrastructure.Messaging;
using Freeside.Infrastructure.Observability;
using Freeside.Infrastructure.Onboarding;
using Freeside.Infrastructure.Payments;
using Freeside.Infrastructure.Payouts.Signed;
using Freeside.Infrastructure.Security;
using Freeside.Infrastructure.Uploads;
using Freeside.Web.Accounts;
using Freeside.Web.Catalog;
using Freeside.Web.Checkout;
using Freeside.Web.Library;
using Freeside.Web.Payments;
using Freeside.Web.Payouts;
using Freeside.Web.Security;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFreesideLogging();

builder.Services.AddBitcoinNetwork();
builder.Services.AddFreesideTelemetry(builder.Configuration, "freeside-web");
builder.Services.AddFreesideDatabase();
builder.Services.AddFreesidePayments(builder.Configuration);
builder.Services.AddFreesideFees(builder.Configuration);

// Writers only (the inbox for webhooks, the outbox for email). The worker runs the queue processors.
builder.Services.AddFreesideMessaging();
builder.Services.AddFreesidePaymentRails();
builder.Services.AddFreesideCheckout(builder.Configuration);
builder.Services.AddFreesideArtifacts(builder.Configuration);
builder.Services.AddFreesideCatalogWeb();
builder.Services.AddFreesideRateLimits(builder.Configuration);
builder.Services.AddFreesideUploads(builder.Configuration);
builder.Services.AddFreesideSignedPayouts(builder.Configuration);
builder.Services.AddFreesideOnboarding();
builder.Services.AddFreesideGeo(builder.Configuration);
builder.Services.RefuseStoreProvisioningKey();
builder.Services.AddFreesideDataProtection(builder.Configuration);
builder.Services.AddFreesideAccounts();
builder.Services.AddFreesideAuthentication();
builder.Services.AddFreesideSecurityHeaders();
builder.Services.AddFreesideHttps(builder.Configuration);
builder.Services.AddRazorPages();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseFreesideHttps();
app.UseFreesideSecurityHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Liveness only. Readiness checks (database, BTCPay) arrive with those dependencies.
app.MapHealthChecks("/healthz");
app.MapBtcpayWebhooks();
app.MapCheckoutStatus();
app.MapFakeArtifacts();
app.MapBuildManifests();
app.MapReceiptKeys();
app.MapFakeQuarantine();
app.MapPayoutTransparency();
app.MapStorefrontThemes();
app.MapTitleMedia();
app.MapRazorPages();

app.Run();
