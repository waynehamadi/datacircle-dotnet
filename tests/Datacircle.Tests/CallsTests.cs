using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Datacircle;
using Xunit;

/// <summary>Each call against a stub API on 127.0.0.1 that packs its answers when gzip is asked; with DATACIRCLE_LIVE=1, each
/// against the live API too.</summary>
public class CallsTests
{
    sealed class Stub : IDisposable
    {
        readonly HttpListener _listener = new();
        public readonly List<(string Target, bool Gzip)> Seen = new();
        public string Base { get; }

        public Stub(Func<string, int, (int Status, string? RetryAfter, string Body)> answer)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Base = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); } catch { return; }
                    var target = context.Request.RawUrl!;
                    var gzip = (context.Request.Headers["Accept-Encoding"] ?? "").Contains("gzip");
                    int count;
                    lock (Seen) { Seen.Add((target, gzip)); count = Seen.Count; }
                    var (status, retryAfter, body) = answer(target, count);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    if (gzip)
                    {
                        var packed = new MemoryStream();
                        using (var zip = new GZipStream(packed, CompressionLevel.Fastest)) zip.Write(bytes, 0, bytes.Length);
                        bytes = packed.ToArray();
                        context.Response.AddHeader("Content-Encoding", "gzip");
                    }
                    if (retryAfter != null) context.Response.AddHeader("Retry-After", retryAfter);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }

    static (int, string?, string) Echo(string target, int _) => (200, null, JsonSerializer.Serialize(new { target }));

    static string Target(JsonElement answer) => answer.GetProperty("target").GetString()!;

    [Fact]
    public async Task EachCallAsksItsPathAndGzip()
    {
        using var stub = new Stub(Echo);
        using var client = new DatacircleClient(stub.Base);
        Assert.Equal("/v1/apis", Target(await client.ApisAsync()));
        Assert.Equal("/v1/apis/serp/best?limit=3", Target(await client.BestAsync("serp", 3)));
        Assert.Equal("/v1/apis/a%20b%2Fc/best", Target(await client.BestAsync("a b/c")));
        Assert.Equal("/v1/plans?api=email-finder&query=hunter%20io&sort=price&limit=5&offset=10",
            Target(await client.PlansAsync("email-finder", "hunter io", Sort.Price, 5, 10)));
        Assert.Equal("/v1/plans", Target(await client.PlansAsync()));
        Assert.Equal("/v1/providers/bright-data?plans=best", Target(await client.ProviderAsync("bright-data", Plans.Best)));
        Assert.Equal("/v1/providers/hunter", Target(await client.ProviderAsync("hunter")));
        Assert.All(stub.Seen, seen => Assert.True(seen.Gzip, seen.Target));
    }

    [Fact]
    public async Task A4xxGivesTheApisWords()
    {
        using var stub = new Stub((_, _) => (404, null, "{\"error\": \"No API serpp\"}"));
        using var client = new DatacircleClient(stub.Base);
        var error = await Assert.ThrowsAsync<DatacircleException>(() => client.BestAsync("serpp"));
        Assert.Equal(404, error.Status);
        Assert.Equal("No API serpp", error.Message);
    }

    [Fact]
    public async Task A5xxIsAStatus()
    {
        using var stub = new Stub((_, _) => (503, null, ""));
        using var client = new DatacircleClient(stub.Base);
        Assert.Equal(503, (await Assert.ThrowsAsync<DatacircleException>(() => client.ApisAsync())).Status);
    }

    [Fact]
    public async Task A429IsWaitedOnce()
    {
        using var stub = new Stub((target, count) => count == 1 ? (429, "1", "{\"error\": \"slow down\"}") : Echo(target, count));
        using var client = new DatacircleClient(stub.Base);
        Assert.Equal("/v1/apis", Target(await client.ApisAsync()));
        Assert.Equal(2, stub.Seen.Count);
    }

    [Fact]
    public async Task ASecond429IsGivenBack()
    {
        using var stub = new Stub((_, _) => (429, "1", "{\"error\": \"slow down\"}"));
        using var client = new DatacircleClient(stub.Base);
        Assert.Equal(429, (await Assert.ThrowsAsync<DatacircleException>(() => client.ApisAsync())).Status);
        Assert.Equal(2, stub.Seen.Count);
    }

    [Fact]
    public async Task LiveCalls()
    {
        if (Environment.GetEnvironmentVariable("DATACIRCLE_LIVE") != "1") return;
        using var client = new DatacircleClient();
        Assert.True((await client.ApisAsync()).GetArrayLength() > 10);
        Assert.Equal("SERP", (await client.BestAsync("serp", 3)).GetProperty("api").GetString());
        Assert.True((await client.PlansAsync(api: "email-finder", sort: Sort.Price, limit: 2)).GetProperty("plans").GetArrayLength() > 0);
        Assert.True((await client.ProviderAsync("bright-data", Plans.Best)).GetProperty("apis").GetArrayLength() > 0);
        Assert.Equal(404, (await Assert.ThrowsAsync<DatacircleException>(() => client.BestAsync("no-such-api-at-all"))).Status);
    }
}
