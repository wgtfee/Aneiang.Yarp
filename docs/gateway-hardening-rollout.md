# Gateway hardening rollout

## Required before a production restart

Configure **Gateway:Security:CutoverMode explicitly** in each production Gateway service.
For an environment variable, use the key Gateway__Security__CutoverMode. Set it
to the site's existing intended mode, Migration or Centralized. Do not choose
Centralized merely to complete this upgrade: it removes compatibility overlays
and needs the normal cutover acceptance with downstream owners. Missing mode in
Production or an unknown mode in any environment now prevents startup. A missing
mode outside Production retains the Migration default for local development.

The repository's platform E2E guide already explicitly configures Centralized.
It requires the real downstream services and an approved test identity; this
hardening change's local validation does not run that suite or change site
configuration. Verify the running root response identifies the chosen mode after
the approved deployment.

## Behavior and measurement

- Diagnostic proxy logs keep the upstream path and the downstream address/path,
  without saving values from the URL query. Body capture remains off by default.
  When enabled, it keeps only complete parseable object/array JSON and masks
  recognized fields; site-specific JSON names can be added to the built-in list.
  Body logging is not a guarantee that arbitrary business fields are safe to
  capture. Do not enable it for identity or other sensitive routes. These changes
  do not retroactively sanitize existing logs or other servers' logging.
- The SQLite queue drops incoming diagnostics when full and reports those drops.
  Recent-view eviction no longer removes detail from queued records. The buffer
  remains bounded; base access logs are not a compliance audit ledger.
- Live QPS is completed YARP pipeline traffic in twelve five-second slices divided
  by 60. Gateway management, WAF blocks before YARP, unhandled failures and aborted
  requests are not included. Latency percentiles are estimates of bucket upper
  bounds, not percentiles of maximums or scaled averages. Long-lived streaming
  requests contribute when they finish. This data is local to a process; do not
  treat a node's values as cluster totals. Historical Operations chart buckets
  remain diagnostic-log counts and intentionally differ from the live QPS badge.
- Retry stays opt-in per route. A committed response is never buffered or replayed
  to enable retries, including large error responses. Streams/range and unknown
  or oversized request bodies bypass retries; only known small bodies can be
  rewound where the route allows it. This means a 503 with an already-sent body
  is returned as received. Cross-destination retry filters the current request's
  candidates rather than editing shared destination health.
- Dashboard bearer permission checks remain live against IAM, as do cookie session
  and access validation. Collapsing those calls requires a coordinated IAM
  contract; do not use an indefinite Gateway authorization cache.

Compare local/isolated runs with identical payloads, path mixes, warm-up, and
concurrency. Record external completed throughput, P95/P99/TTFB, bytes allocated
per request, GC and diagnostic drop count. Compare logging disabled, metadata-only
and narrowly scoped body diagnostics separately. The functional tests establish
correctness, not a production throughput gain.
