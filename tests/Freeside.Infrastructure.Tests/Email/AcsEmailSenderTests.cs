using System.Net;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Freeside.Core.Bitcoin;
using Freeside.Core.Email;
using Freeside.Infrastructure.Email;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Freeside.Infrastructure.Tests.Email;

/// <summary>
/// The ACS adapter (#17, ADR 0017) against a recorded HTTP exchange: what it sends, how it
/// authenticates, and that a refusal reaches the outbox as an exception after one attempt.
/// </summary>
public sealed class AcsEmailSenderTests
{
    private static readonly Uri _endpoint = new("https://acs-freeside-test.unitedstates.communication.azure.com/");

    [Fact]
    public async Task Sends_plain_text_from_the_bare_address_with_a_bearer_token_and_no_tracking()
    {
        var handler = new RecordingHandler(HttpStatusCode.Accepted);
        var sender = Sender(handler);

        await sender.SendAsync(new EmailMessage("buyer@example.net", "Your sign-in link", "https://freesidegames.com/login/abc"), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("acs-freeside-test.unitedstates.communication.azure.com", request.Uri.Host);
        Assert.Equal("/emails:send", request.Uri.AbsolutePath);
        Assert.Equal("Bearer test-token", request.Authorization);

        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("no-reply@freesidegames.com", root.GetProperty("senderAddress").GetString());
        Assert.Equal("buyer@example.net", root.GetProperty("recipients").GetProperty("to")[0].GetProperty("address").GetString());
        Assert.Equal("Your sign-in link", root.GetProperty("content").GetProperty("subject").GetString());
        Assert.Equal("https://freesidegames.com/login/abc", root.GetProperty("content").GetProperty("plainText").GetString());
        Assert.False(root.GetProperty("content").TryGetProperty("html", out _));
        Assert.True(root.GetProperty("userEngagementTrackingDisabled").GetBoolean());
    }

    [Fact]
    public async Task Asks_for_a_Communication_Services_token()
    {
        var credential = new FakeCredential();
        var sender = Sender(new RecordingHandler(HttpStatusCode.Accepted), credential);

        await sender.SendAsync(new EmailMessage("buyer@example.net", "s", "b"), TestContext.Current.CancellationToken);

        Assert.Equal(["https://communication.azure.com//.default"], credential.Scopes);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_refusal_throws_after_one_attempt_so_the_outbox_retries(HttpStatusCode status)
    {
        var handler = new RecordingHandler(status);
        var sender = Sender(handler);

        var ex = await Assert.ThrowsAsync<RequestFailedException>(
            () => sender.SendAsync(new EmailMessage("buyer@example.net", "s", "b"), TestContext.Current.CancellationToken));

        Assert.Equal((int)status, ex.Status);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("https://acs-x.unitedstates.communication.azure.com/", true)]
    [InlineData(null, false)]
    [InlineData("http://acs-x.unitedstates.communication.azure.com/", false)]
    [InlineData("https://acs-x.example.com/", false)]
    [InlineData("https://communication.azure.com.example.com/", false)]
    [InlineData("https://acs-x.unitedstates.communication.azure.com/emails", false)]
    public void The_endpoint_must_be_an_Azure_Communication_Services_https_endpoint(string? endpoint, bool valid)
    {
        var options = new EmailOptions
        {
            Adapter = EmailAdapter.Acs,
            From = "Freeside <no-reply@freesidegames.com>",
            Acs = { Endpoint = endpoint is null ? null : new Uri(endpoint) },
        };

        var result = new EmailOptionsValidator(Options.Create(new BitcoinOptions { Network = "signet" })).Validate(null, options);

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.Contains("Email:Acs:Endpoint", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_ACS_adapter_needs_no_SMTP_settings()
    {
        var options = new EmailOptions
        {
            Adapter = EmailAdapter.Acs,
            From = "no-reply@freesidegames.com",
            Acs = { Endpoint = _endpoint },
            Smtp = { Host = null, UseTls = false },
        };

        var result = new EmailOptionsValidator(Options.Create(new BitcoinOptions { Network = "mainnet" })).Validate(null, options);

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    private static AcsEmailSender Sender(RecordingHandler handler, TokenCredential? credential = null)
    {
        var options = Options.Create(new EmailOptions
        {
            Adapter = EmailAdapter.Acs,
            From = "Freeside <no-reply@freesidegames.com>",
            Acs = { Endpoint = _endpoint },
        });
        return new AcsEmailSender(options, NullLogger<AcsEmailSender>.Instance, credential ?? new FakeCredential(), new HttpClientTransport(new HttpClient(handler)));
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string Body);

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));

            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.Accepted)
            {
                response.Headers.Add("Operation-Location", new Uri(_endpoint, "emails/operations/op-1?api-version=2025-09-01").ToString());
                response.Headers.Add("operation-id", "op-1");
                response.Content = new StringContent("""{"id":"op-1","status":"Running"}""", System.Text.Encoding.UTF8, "application/json");
            }
            else
            {
                response.Headers.Add("Retry-After", "60");
                response.Content = new StringContent("""{"error":{"code":"TooManyRequests","message":"refused"}}""", System.Text.Encoding.UTF8, "application/json");
            }

            return response;
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public List<string> Scopes { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Scopes.AddRange(requestContext.Scopes);
            return new AccessToken("test-token", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
