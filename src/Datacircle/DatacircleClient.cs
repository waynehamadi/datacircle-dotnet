using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Datacircle
{
    /// <summary>How <see cref="DatacircleClient.PlansAsync"/> orders the plans.</summary>
    public enum Sort
    {
        /// <summary>Best score first.</summary>
        Score,
        /// <summary>By provider.</summary>
        Provider,
        /// <summary>Cheapest first.</summary>
        Price,
    }

    /// <summary>Which plans <see cref="DatacircleClient.ProviderAsync"/> gives with each API.</summary>
    public enum Plans
    {
        /// <summary>Every plan.</summary>
        All,
        /// <summary>Its best plan and its count of plans.</summary>
        Best,
        /// <summary>No plans, its ranks alone.</summary>
        None,
    }

    /// <summary>A call that gave no data: a 4xx with the API's words, or another answer than 200.</summary>
    public sealed class DatacircleException : Exception
    {
        /// <summary>The HTTP status, 0 when the API answered nothing.</summary>
        public int Status { get; }

        /// <summary>A call that gave no data.</summary>
        public DatacircleException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
    }

    /// <summary>
    /// Client for the open Datacircle API (https://api.datacircle.dev/v1): find the best GTM APIs. No key, no account.
    /// Each method is one call and returns the API's JSON. https://datacircle.dev
    /// </summary>
    public sealed class DatacircleClient : IDisposable
    {
        /// <summary>The API's address.</summary>
        public const string BaseUrl = "https://api.datacircle.dev/v1";

        static readonly string Agent = "datacircle-dotnet/" + typeof(DatacircleClient).Assembly.GetName().Version!.ToString(3);

        /// <summary>The longest a 429 is waited for, and the wait when its Retry-After says none.</summary>
        static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);

        readonly HttpClient _http;
        readonly bool _ownsHttp;
        readonly string _base;

        /// <summary>A client of https://api.datacircle.dev/v1, or of <paramref name="baseUrl"/> (a test server).</summary>
        public DatacircleClient(string baseUrl = BaseUrl)
            : this(new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate })
            { Timeout = TimeSpan.FromSeconds(60) }, baseUrl, ownsHttp: true)
        {
        }

        /// <summary>
        /// A client on an HttpClient of yours (IHttpClientFactory's). Give its handler AutomaticDecompression, as some answers
        /// pass 10 MB whole.
        /// </summary>
        public DatacircleClient(HttpClient http, string baseUrl = BaseUrl) : this(http, baseUrl, ownsHttp: false)
        {
        }

        DatacircleClient(HttpClient http, string baseUrl, bool ownsHttp)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _base = (baseUrl ?? throw new ArgumentNullException(nameof(baseUrl))).TrimEnd('/');
            _ownsHttp = ownsHttp;
        }

        /// <summary><c>GET /apis</c>: the list of benchmarked APIs.</summary>
        public Task<JsonElement> ApisAsync(CancellationToken cancel = default) => GetAsync("/apis", null, cancel);

        /// <summary><c>GET /apis/{slug}/best</c>: the best providers for one API, like <c>serp</c>.</summary>
        public Task<JsonElement> BestAsync(string slug, int? limit = null, CancellationToken cancel = default) =>
            GetAsync($"/apis/{Uri.EscapeDataString(slug)}/best", new[] { ("limit", limit?.ToString()) }, cancel);

        /// <summary><c>GET /plans</c>: every plan, found by API or search text, sorted by score, provider or price.</summary>
        public Task<JsonElement> PlansAsync(string? api = null, string? query = null, Sort? sort = null, int? limit = null, int? offset = null,
            CancellationToken cancel = default) =>
            GetAsync("/plans", new[]
            {
                ("api", api), ("query", query), ("sort", sort?.ToString().ToLowerInvariant()), ("limit", limit?.ToString()),
                ("offset", offset?.ToString()),
            }, cancel);

        /// <summary><c>GET /providers/{slug}</c>: one provider's ranks on every API, with the plans <paramref name="plans"/> asks.</summary>
        public Task<JsonElement> ProviderAsync(string slug, Plans? plans = null, CancellationToken cancel = default) =>
            GetAsync($"/providers/{Uri.EscapeDataString(slug)}", new[] { ("plans", plans?.ToString().ToLowerInvariant()) }, cancel);

        /// <summary>One GET of the API, its JSON parsed. A 429 is waited for once, as its Retry-After says.</summary>
        async Task<JsonElement> GetAsync(string path, IEnumerable<(string Name, string? Value)>? query, CancellationToken cancel)
        {
            var pairs = (query ?? Enumerable.Empty<(string, string?)>()).Where(p => p.Value != null)
                .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}").ToList();
            var url = _base + path + (pairs.Count > 0 ? "?" + string.Join("&", pairs) : "");
            for (var waited = false; ; waited = true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.TryAddWithoutValidation("User-Agent", Agent);
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
                }
                catch (TaskCanceledException e) when (!cancel.IsCancellationRequested)
                {
                    throw new DatacircleException(0, "Datacircle's API did not answer in time: try again later", e);
                }
                catch (HttpRequestException e)
                {
                    throw new DatacircleException(0, "Datacircle's API could not be reached: " + e.Message, e);
                }
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status == 429 && !waited)
                    {
                        await Task.Delay(RetryAfter(response.Headers.RetryAfter), cancel).ConfigureAwait(false);
                        continue;
                    }
                    var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (status >= 400 && status < 500)
                    {
                        throw new DatacircleException(status, ErrorWords(body) ?? $"Datacircle's API answered {status}");
                    }
                    if (status != 200)
                    {
                        throw new DatacircleException(status, $"Datacircle's API answered {status}: try again later");
                    }
                    try
                    {
                        using var document = JsonDocument.Parse(body);
                        return document.RootElement.Clone();
                    }
                    catch (JsonException e)
                    {
                        throw new DatacircleException(status, "Datacircle's API answered no JSON: " + e.Message, e);
                    }
                }
            }
        }

        static string? ErrorWords(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.String && error.GetString()!.Length > 0
                    ? error.GetString()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        static TimeSpan RetryAfter(RetryConditionHeaderValue? header)
        {
            var wait = header?.Delta;
            return wait is { } delta && delta >= TimeSpan.FromSeconds(1) && delta <= LongestWait ? delta : LongestWait;
        }

        /// <summary>Disposes the HttpClient the client made, never one you gave it.</summary>
        public void Dispose()
        {
            if (_ownsHttp)
            {
                _http.Dispose();
            }
        }
    }
}
