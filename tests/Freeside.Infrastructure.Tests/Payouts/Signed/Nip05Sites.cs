using System.Net;
using System.Text;

namespace Freeside.Infrastructure.Tests.Payouts.Signed;

/// <summary>Developers' sites: each identifier's <c>/.well-known/nostr.json</c>.</summary>
internal sealed class Nip05Sites : HttpMessageHandler, IHttpClientFactory
{
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = new(StringComparer.Ordinal);

    public void Pin(string nip05, string pubKey)
    {
        var local = nip05[..nip05.IndexOf('@', StringComparison.Ordinal)];
        Serve(nip05, HttpStatusCode.OK, "{\"names\":{\"" + local + "\":\"" + pubKey + "\"}}");
    }

    public void Serve(string nip05, HttpStatusCode status, string body)
    {
        lock (_answers)
        {
            _answers[nip05] = (status, body);
        }
    }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var local = Uri.UnescapeDataString(uri.Query["?name=".Length..]);
        (HttpStatusCode Status, string Body) answer;
        lock (_answers)
        {
            if (uri.Scheme != "https" || uri.AbsolutePath != "/.well-known/nostr.json" || !_answers.TryGetValue($"{local}@{uri.Host}", out answer))
            {
                throw new HttpRequestException("No such host.");
            }
        }

        var response = new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") };
        if (answer.Status == HttpStatusCode.Found)
        {
            response.Headers.Location = new Uri("https://elsewhere.example/.well-known/nostr.json");
        }

        return Task.FromResult(response);
    }
}
