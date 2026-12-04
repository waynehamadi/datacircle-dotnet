# Datacircle

Find the best GTM APIs. We benchmark all the GTM APIs and we put the results on our website: https://datacircle.dev

A small .NET client for the open Datacircle API (https://api.datacircle.dev/v1): no key, no account. The client finds the best providers for each kind of API. Kinds of API include SERP, web search, web scraping, email finder and email verification.

```
dotnet add package Datacircle
```

```csharp
using Datacircle;

using var datacircle = new DatacircleClient();
var apis = await datacircle.ApisAsync();                       // the list of benchmarked APIs
var best = await datacircle.BestAsync("serp", limit: 3);        // the best providers for one API
var plans = await datacircle.PlansAsync(api: "email-finder", sort: Sort.Price, limit: 5);
var provider = await datacircle.ProviderAsync("bright-data", Plans.Best); // one provider's ranks
Console.WriteLine(best.GetProperty("plans")[0].GetProperty("provider"));
```

Each method makes one API call:

- `ApisAsync()`: `GET /apis`, the list of benchmarked APIs
- `BestAsync(slug, limit)`: `GET /apis/{slug}/best`, the best providers for one API
- `PlansAsync(api, query, sort, limit, offset)`: `GET /plans`, every plan, found by API or search text, sorted by score, provider or price
- `ProviderAsync(slug, plans)`: `GET /providers/{slug}`, one provider's ranks on every API

Each method returns the API's JSON as a `JsonElement`. A failed call throws a `DatacircleException` with the API's error message and HTTP status code. The client asks for packed answers (gzip) and unpacks them. On a 429, the client waits once for the time in the `Retry-After` header. The spec: https://api.datacircle.dev/v1/openapi.json. The API takes at most 60 calls a minute from one address. Every plan also sits in one file at https://datacircle.dev/datacircle.json.

The client runs on .NET 8 and on .NET Standard 2.0 (.NET Framework 4.6.2 and later). To use your own `HttpClient`, pass the `HttpClient` to `new DatacircleClient(http)`. Set `AutomaticDecompression` on the `HttpClient` handler.

MIT license.
