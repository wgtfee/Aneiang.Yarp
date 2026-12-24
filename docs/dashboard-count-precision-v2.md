# Dashboard cumulative count precision (Y18)

Source compatibility contract; no deployment, database migration, timestamp normalization, or notification/credential change.

## Endpoints and range

- Existing GET /api/stats is retained with the same JSON field names, number types, permissions, ordinary values, no-data response and cache lifetime. Nonnegative source cumulative counters that previously wrapped beyond Int32.MaxValue are saturated at 2,147,483,647 in V1. Legacy callers that need the true high value must use V2 rather than treat the saturation as an exact number.
- New GET /api/stats/v2 returns the same envelope and ordinary metric fields, but cumulative totalRequests, successCount, errorCount and each statusCodes/topRoutes/topClusters count are invariant decimal strings carrying the original signed Int64 value without JavaScript-number conversion. Example: "9007199254740993". Sorting by the original 64-bit values occurs before either projection, not by the saturated V1 count, string, or rounded JavaScript number.
- requestsPerMin is an existing window rate rather than a cumulative counter; its numeric type, sampling/SQL-provider semantics, latency percentiles, and rates remain unchanged. This change neither extends the storage-provider rate/percentile arithmetic nor the time-bucket traffic/operations contract.
- Both routes share the same cached snapshot pair; the new route does not run another SQL aggregate or log-buffer traversal for the same cached sample. Existing cache expiry, source priority, empty behavior and authorization filter remain. Counts describe the same snapshot semantics as before, not a newly atomic global measurement.
- Existing V1 consumers need not change, including rollback to the former endpoint. The two bundled dashboard statistics renderers use V2, require deployed V2 server assets, and render exact decimal strings through BigInt. Charts use approximate Numbers for geometry/ratios only; labels, legend and tooltip use decimal counts, and chart reuse refreshes the exact metadata. Status groups are accumulated using BigInt. Old unsafe numeric values are not silently formatted as exact. Server/client source versions should be deployed together.

## Verification scope

Large counters are seeded in the real lock-free counter state and a genuine long-typed repository result fixture (not billions of fabricated rows), then queried via actual authenticated HTTP. Small real SQLite aggregation, sequential/parallel buffer fallback, empty source, unauthorized V1/V2, same cached snapshot, exact sorting/display at Int32/JS-safe/Int64 bounds are covered. Source-only verification is separate from a live deployment, rate/traffic widening, and actual multi-node load tests.
