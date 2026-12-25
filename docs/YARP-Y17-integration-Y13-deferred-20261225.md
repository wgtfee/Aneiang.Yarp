# YARP integration note: Y17 included, Y13 deferred (2026-12-25)

**Included: Y17 rate limiting.** The verified change is `5c93b52ff096d0112cc24aed1c06bbcbe553353a` (parent `dfb799f3d27d000b7d7bb4c0f691ffa6712054fb`). It reduces route-matching overhead on the .NET 8 runtime while preserving the original LINQ matching behavior on .NET 9+; it does not add a cross-request route cache. The candidate passed 242/242 tests and 6/6 independent checks. In the isolated 1,024-route middleware benchmark, last-match cost fell from 13.48 to 7.30 microseconds and no-match cost from 15.31 to 7.51 microseconds. These are middleware timings, not production request-latency figures.

**Not included: Y13 stable deep pagination.** Keep the current notification-history query, database schema and indexes unchanged. R2 passed 21/21 targeted checks and 263/263 combined checks, but only 1 of 18 p95 comparisons against the old query met the 10% tolerance. A separate shallow-page experiment met it in 0 of 8 cases. With SQLite rollback journaling, concurrent write p95 rose from 10.06 to 158.67 ms (about 15.8×). The R2 implementation and experimental tests are not part of this integration. Reconsider a query/index change only after matching representative filter combinations and read/write loads to an agreed performance limit.

Isolated evidence (SHA-256):
- Y17 `rate-hotpath-dfb799f3-20261224/verification.zip`: `F0D7E2D3F30A140AA648BDF1E445CD906F7DB735639D46270D09737ABFFCFF34`.
- Y13 `y13-single-tie-design-20261225/Y13-R2-RUNTIME-VERIFIED-20261225.zip`: `B43612419ED41D3F4D44FD3104B057152238EB95F99BD40FC5AD3BB6F8409AD1`.
