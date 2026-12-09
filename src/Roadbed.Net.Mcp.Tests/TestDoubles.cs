namespace Roadbed.Net.Mcp.Tests;

using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Roadbed.Net.Mcp.Configuration;
using Roadbed.Net.Mcp.Fetching;
using Roadbed.Net.Mcp.Validation;

/// <summary>
/// A resolver that answers from a table instead of DNS, so zone 3 is exercised without a
/// network and a host can be made to point wherever a test needs it to.
/// </summary>
internal sealed class StubAddressResolver : IAddressResolver
{
    private readonly Dictionary<string, IPAddress[]> _answers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the hosts this resolver was asked about, in order.</summary>
    public List<string> Queried { get; } = [];

    /// <summary>Gets or sets the answer given for a host with no explicit entry.</summary>
    public IPAddress[] Default { get; set; } = [IPAddress.Parse("93.184.216.34")];

    /// <summary>
    /// Sets the addresses the resolver answers with for a host.
    /// </summary>
    /// <param name="host">The host to answer for.</param>
    /// <param name="addresses">The addresses to answer with, in order.</param>
    /// <returns>This resolver, so entries can be chained.</returns>
    public StubAddressResolver Add(string host, params string[] addresses)
    {
        this._answers[host] = Array.ConvertAll(addresses, IPAddress.Parse);
        return this;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
    {
        this.Queried.Add(host);

        var answer = this._answers.TryGetValue(host, out var addresses) ? addresses : this.Default;
        return Task.FromResult<IReadOnlyList<IPAddress>>(answer);
    }
}

/// <summary>
/// A handler that answers from a script keyed by absolute URL, so redirect chains can be
/// built exactly and nothing leaves the machine.
/// </summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the absolute URLs this handler was asked for, in order.</summary>
    public List<string> Requested { get; } = [];

    /// <summary>Gets or sets an exception to throw instead of answering.</summary>
    public Exception? Throw { get; set; }

    /// <summary>
    /// Sets the response the handler gives for a URL.
    /// </summary>
    /// <param name="url">The absolute URL to answer.</param>
    /// <param name="respond">Builds the response each time the URL is requested.</param>
    /// <returns>This handler, so routes can be chained.</returns>
    public StubHttpMessageHandler Route(string url, Func<HttpResponseMessage> respond)
    {
        this._routes[url] = respond;
        return this;
    }

    /// <summary>
    /// Answers a URL with a redirect.
    /// </summary>
    /// <param name="url">The absolute URL to answer.</param>
    /// <param name="status">The redirect status.</param>
    /// <param name="location">The Location header value, sent as is.</param>
    /// <returns>This handler, so routes can be chained.</returns>
    public StubHttpMessageHandler RouteRedirect(string url, HttpStatusCode status, string location)
    {
        return this.Route(url, () =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.TryAddWithoutValidation("Location", location);
            return response;
        });
    }

    /// <summary>
    /// Answers a URL with a text body.
    /// </summary>
    /// <param name="url">The absolute URL to answer.</param>
    /// <param name="body">The body text.</param>
    /// <param name="status">The status code.</param>
    /// <param name="contentType">The media type of the body.</param>
    /// <returns>This handler, so routes can be chained.</returns>
    public StubHttpMessageHandler RouteBody(
        string url,
        string body,
        HttpStatusCode status = HttpStatusCode.OK,
        string contentType = "text/html")
    {
        return this.Route(url, () => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        });
    }

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        this.Requested.Add(url);

        if (this.Throw is not null)
        {
            throw this.Throw;
        }

        if (!this._routes.TryGetValue(url, out var respond))
        {
            throw new HttpRequestException($"The test defined no route for '{url}'.");
        }

        return Task.FromResult(respond());
    }
}

/// <summary>
/// Assembles a <see cref="FetchService"/> over the test doubles.
/// </summary>
internal static class TestFactory
{
    /// <summary>
    /// Builds the configuration the tests share, with host spacing off.
    /// </summary>
    /// <returns>The configuration.</returns>
    public static FetchConfig Config()
    {
        // No spacing delay: politeness is tested on its own, and every other test would
        // otherwise pay a second per hop.
        return new FetchConfig { MinHostIntervalMilliseconds = 0 };
    }

    /// <summary>
    /// Builds a fetch service over the given test doubles.
    /// </summary>
    /// <param name="handler">The scripted HTTP handler.</param>
    /// <param name="resolver">The scripted address resolver.</param>
    /// <param name="config">The configuration, or the shared test configuration when omitted.</param>
    /// <returns>The fetch service.</returns>
    public static FetchService Fetcher(
        StubHttpMessageHandler handler,
        StubAddressResolver resolver,
        FetchConfig? config = null)
    {
        config ??= Config();

        return new FetchService(
            new HttpClient(handler),
            config,
            new DestinationGuard(resolver),
            new UsageCounter(config),
            new HostSpacing(config, TimeProvider.System),
            NullLogger<FetchService>.Instance);
    }

    /// <summary>
    /// Reads a fixture file copied to the test output.
    /// </summary>
    /// <param name="name">The fixture's file name.</param>
    /// <returns>The fixture's text.</returns>
    public static string Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        return File.ReadAllText(path);
    }
}
