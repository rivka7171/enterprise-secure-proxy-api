# Design notes

A configuration-driven proxy. The caller names an operation; destination, HTTP method and path come only from the database. Anything not explicitly configured is refused, and nothing reaches the destination until every check has passed.

One API project (`Controllers`, `Proxy`, `Security`, `Data`, `Audit`, `Errors`, `Middleware`) and one test project. Every pipeline stage throws `ProxyException`; `ProxyExecutor` turns it into a problem response and the audit row. An unknown exception becomes a generic 500.

## Request flow

1. Rate limit (per caller address), correlation ID, POST only (405), JSON content type (415), body read under a byte cap.
2. Envelope: exactly `clientId` plus `json` or `encryptedPayload`. Unknown or duplicate fields: 400.
3. Operation lookup by `clientId` (exact match): 404. Operation disabled: 403. Destination missing or disabled: 503.
4. Configuration sanity (https only, port allowlist, method allowlist, safe path template): 503 `invalid_configuration`.
5. Size against the operation's `MaxRequestBytes`: 413.
6. Decrypt if the operation requires it. Plain JSON sent to an encrypted operation is rejected.
7. `urlId` must be present, then parameter rules and the unknown-parameter policy: 400.
8. Build the URL from the template: escape values, verify scheme, host, port and base path.
9. Header allowlist minus a hard deny list.
10. Per-destination concurrency limit (429).
11. Write the audit row, the last step before the network.
12. Send, map the response, stream it through a byte counter.
13. Complete the audit row, write one structured log line.

Steps 1 to 10 never touch the network. Every rejection test asserts that the mock destination received nothing.

## Assumptions where the task is unclear

| Gap in the task | Decision |
|---|---|
| No base repository was supplied | Built from the empty scaffold. `DEFECT-REPORT.md` lists only defects found and fixed during development. |
| Request example is broken | `{ "clientId": "<operation key>", "json": { ... } }`, or `encryptedPayload` instead of `json` for encrypted operations. Any other field is rejected. |
| `urlId` is never defined | A required key in `json`: an opaque identifier matching `^[A-Za-z0-9_-]{1,64}$`, never a URL. A parameter rule may only tighten it. |
| Algorithm and layout for "data protection" | AES-256-GCM, request only. `encryptedPayload` = base64(nonce 12 bytes, ciphertext, tag 16 bytes). The `clientId` is the authenticated data, so a payload cannot be replayed against another operation. The plaintext is the same `json` object and goes through normal validation. |
| Which methods can be "invalid" (test 6) | A non-POST call to the endpoint (405), a `method` field in the envelope (400), and an operation configured with a method outside GET, POST, PUT, PATCH, DELETE (503). |
| Timeout on destination or operation | The operation's value, when set, overrides the destination's. |
| Upstream status handling | 2xx and 4xx pass through. 5xx becomes 502 with the upstream status in the body and the upstream body dropped. 3xx is never followed and becomes 502. `X-Proxy-Source: proxy` or `upstream` tells the two sources apart. |
| Response size limit | `Destinations.MaxResponseBytes`, default 10 MB. |
| Sensitive headers | Never forwarded: Authorization, Proxy-Authorization, Cookie, Host, hop-by-hop and framing headers, Forwarded, X-Forwarded-*, X-Correlation-Id, and the method and path override headers. Anything else is forwarded only if the operation allowlists it. |
| Outcome categories | `Forwarded`, `Rejected`, `Failed`, `Cancelled`. |
| No update endpoint, yet stale updates must return 409 | Minimal admin API for operations (below). |
| Authentication profiles for destinations, caller authentication | Not implemented. The proxy adds no credentials to upstream calls. |

## Audit policy

A forwarded request must have its audit row stored first. If that fails the request is refused with 503 and nothing is forwarded: a request with side effects that cannot be traced is worse than a refused one. The cost is that SQL Server downtime stops forwarding; the configuration cache keeps rejections fast meanwhile.

The row first reads `Failed` / `in_progress`, so a crash leaves an honest trace. The final update and the rows of rejected requests are best-effort (5 second limit): on failure the same fields go to the structured log, never payloads or headers, and the response does not change. A buffered queue was rejected because it allows side effects without a durable trace after a crash. Rate-limit rejections are logged but not audited, so a flood does not become a flood of writes.

## Configuration cache

A per-process dictionary with a 30 second absolute expiry (`Proxy:ConfigCacheSeconds`). Operation, destination, rules and encryption profile load together as one immutable snapshot. Misses are not cached. An admin update clears the cache of the process that handled it at once; with several instances a change is effective everywhere within the expiry (eventual consistency, bounded delay).

Requests already running when an operation or destination is disabled finish with the snapshot they started with, bounded by their timeout. Aborting them would leave an upstream side effect with an unknown result.

## Configuration updates

`GET` and `PUT /api/admin/operations/{id}`, protected by `X-Admin-Key` (constant-time comparison; closed when no key is configured). `GET` returns the `rowversion` as `ETag`; `PUT` requires it in `If-Match`. Missing: 428. Malformed: 400. Stale: 409, nothing changes. The version is checked early and again by the database, so two concurrent writers cannot both win. Each change writes a `ConfigurationHistory` row (field, old and new value, time); configuration holds no secrets. Parameter and header rules are not editable through this API.

## Retry and idempotency

The proxy never retries an upstream call. After a timeout or a connection error it cannot know whether the destination processed the request, so repeating a POST, PUT, PATCH or DELETE could duplicate a side effect. The caller gets 502 or 504 and decides. Retrying a GET after a failed connection would be safe but is not implemented. To prevent duplicates for POST, an operation may allowlist an idempotency header such as `Idempotency-Key`; it is forwarded and the caller retries with the same key. The proxy does not deduplicate.

## Timeouts, cancellation and size limits

One named client from `IHttpClientFactory` (no redirects, no cookies, no system proxy, no decompression; `HttpClient.Timeout` infinite). The per-call timeout is a linked token of the caller's token plus `CancelAfter`. Caller cancellation is outcome `Cancelled` (499, no body); a timeout alone is 504.

The envelope is read under a hard cap (`Proxy:MaxEnvelopeBytes`, 1 MB), then checked against the operation limit. Responses are never loaded whole: a declared length over the limit is refused before reading, otherwise the body is copied in chunks through a counter. The first chunk is checked before any header is written, so an oversized response can still become a clean 502; overflow after that aborts the connection.

## Resilience

- Rate limit: fixed window per caller address, 429 with `Retry-After`. Behind a reverse proxy, forwarded headers must be configured.
- Bounded concurrency: a per-destination counter against `MaxConcurrency`, no queue. Full means 429 `destination_busy`.
- Circuit breaking: not implemented (the task allows discussing it). It would be kept per destination, open on repeated connection failures, timeouts and 5xx, and answer 503 while open. It never repeats a request.

## Encryption keys

`IKeyProvider.GetKey(reference)` returns a 32-byte key. The local implementation reads `Encryption:Keys:<reference>` (base64) from environment variables or user secrets; the database stores only the reference. A missing or malformed key fails closed with 503. Every payload failure returns the same public error. A production deployment replaces the implementation with a secret manager.

## Threat model

| Threat | Mitigation |
|---|---|
| Caller picks destination, method or path (SSRF) | They come only from the database. Envelope fields are strict. The URL is rebuilt and verified (scheme, host, port, base path). |
| Path traversal, double encoding | Path values must match `^[A-Za-z0-9._~-]+\z` and not be `.` or `..`. Nothing is decoded again; query values are escaped. |
| SSRF through DNS or redirects | No redirects. The connection callback resolves the name and refuses loopback, link-local (including 169.254.169.254), multicast, unspecified and, unless the destination allows it, private addresses. This also covers DNS rebinding. |
| Header leakage | Per-operation allowlist minus a hard deny list. Responses are filtered by allowlist. |
| Information leakage | One problem format, stable codes, no hosts, stack traces or cipher details; upstream 5xx bodies dropped; HTTP client logging disabled because it logs full URLs. |
| Resource exhaustion | Timeouts, byte caps both ways, rate limit, per-destination concurrency, regex timeouts on configured patterns. |
| Stale or concurrent configuration changes | `rowversion` with 409, history rows, bounded cache. |

Limits: caller authentication is out of scope and expected from a gateway in front; only the request is encrypted; the cache is per process; the admin key is a single shared secret.

## Tests

xUnit on `WebApplicationFactory` with SQLite in memory, so no SQL Server is needed. `RecordingHandler` is the primary handler of the upstream client and records every request it receives. SQLite has no `rowversion`, so a test interceptor emulates the token there; a schema test checks that the production model uses `rowversion`. The migration and the running application were also checked by hand against SQL Server LocalDB. The 409 path is not covered by an automated test on SQL Server.
