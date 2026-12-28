# Y11: dashboard SQL waits

Scope: the remaining cold SQL branches of GET /api/stats, GET /api/stats/v2, and
GET /api/operations/top-issues from base 17e29bb6. The alert-summary and traffic
endpoints already use asynchronous waits. This removes synchronous waiting in
these identified HTTP actions, not synchronous disk access inside the SQLite provider.

- Pass the current request cancellation token to the repository and await the
  result without retaining a request worker during an asynchronous storage wait.
- Do not cache a cancelled computation or its memory fallback, including when
  the provider returns normally after a disconnect. Concurrent cold readers
  remain independent. Do not suppress other readers or coalesce misses.
- Keep authentication, HTTP routes, stats shapes (including V1 numeric and V2
  exact counts), priorities, cache lifetimes, and ordinary-failure fallback.
- The dashboard is packaged for NuGet. Preserve its original public synchronous
  `IActionResult` signatures for existing compiled direct consumers. The three
  legacy methods are marked `NonAction`, do not require an HTTP context, and retain
  the original no-request-cancellation, SQL, cache and memory-fallback semantics.
  The HTTP routes invoke separately named asynchronous methods, retaining the
  original MVC action names via `ActionName`; no route calls a synchronous bridge.
  Both paths share the same projections and cache keys.

## Validation

- Three real loopback HTTP routes, private in-memory SQLite: hold the repository
  initialization semaphore, disconnect before unlocking, observe completion with
  no fallback cached. Then read two real rows, add a third, observe the cached
  two and the fresh three after cache eviction.
- Additional HTTP tests cover independent peers during cancellation, a provider
  returning normally after cancellation, ordinary provider failure, denied
  requests and cache reuse. Added route discovery/API Explorer and legacy direct
  call coverage. Final compatibility candidate: 15/15 new cases and 257/257
  Release net8, retaining all 242 baseline and all 254 first-candidate test
  names, IDs, and outcomes. Dashboard net9 Release builds with no errors.
- A standalone consumer was compiled once against the actual old dashboard
  assembly (SHA-256 `9af2c9715059af47572e6151c8bb3722604894c2894ceee30872d64a1cdbe80e`).
  The exact same consumer DLL (SHA-256
  `3e4a5e3c1d8947044dcf953d980af8e486450be45427bd7932d15c5cfcd4905c`)
  passed SQL-success and provider-fault/fallback cases in four fresh runtimes
  with old/new/new/old assembly order. Its compiled direct calls covered
  original V1/V2 and both default and explicit top-issues counts, without an
  HttpContext. Negative control: the rejected first awaitable-only assembly
  returned the expected MissingMethodException (exit 42) for the same consumer.
  Route/action/HTTP method/query type and ApiExplorer output were identical
  across all four positive runs; top-issues retains one optional integer query
  parameter `count` with default 5; old bridges are not endpoints.

## Performance evidence and limits

Real loopback Kestrel; synthetic asynchronous storage wait of 30 ms, not real SQL
disk latency. Assembly comparison uses source-identical baseline (5c93b52; its
17e29bb6 successor only changed documentation), matching test host/dependencies,
Release net8. Independent processes in old/new/new/old order; per endpoint and
per process: 12 cold warm-ups, then 35 cold and 200 warm samples. Values below are
the average of the two runs' per-run quantiles for each variant.

| GET | Cold server synchronous prefix p50, old/new, ms | Cold end-to-end p95, old/new, ms | Warm end-to-end p95, old/new, ms |
| --- | ---: | ---: | ---: |
| top-issues?count=3 | 30.381 / 0.125 | 31.946 / 31.723 | 0.390 / 0.331 |
| stats | 30.103 / 0.056 | 31.056 / 31.168 | 0.275 / 0.208 |
| stats/v2 | 30.188 / 0.052 | 31.095 / 31.343 | 0.164 / 0.201 |

Prefix = time until middleware's HTTP continuation first returns to its caller,
not the whole request and not CPU time. Cold end-to-end median remained about
30 ms. Warm V2 p95 is 22.1% higher (absolute +0.036 ms) and p50 is 20.9% higher
(absolute +0.024 ms) on this sub-millisecond sample. Cold V2 p95 is +0.8%.
Record those small regressions rather than claiming universal acceleration.
No claim of faster on-disk SQLite, process-wide throughput, interruption of
in-progress SQLite native I/O, or deployment.
