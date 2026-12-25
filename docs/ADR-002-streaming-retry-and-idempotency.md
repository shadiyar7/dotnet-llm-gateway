# ADR-002: First-Chunk-Only Streaming Retries, Save-Before-Enqueue Idempotency, and Gated Fault Injection

- **Status:** Accepted
- **Date:** 2026-12-25
- **Context:** `dotnet-llm-gateway` (production-hardening review)

## Context

A strict post-build review of `dotnet-llm-gateway` surfaced three subtle distributed-systems defects that matter in real production LLM traffic:

1. **Mid-stream retry token splicing:** wrapping the full `await foreach` streaming loop inside Polly's `ResiliencePipeline.ExecuteAsync` prevented *cross-provider* fallback after the first token, but still allowed *same-provider* Polly retries to restart the stream from token 1 and concatenate duplicate tokens into the caller's `ChannelWriter`.
2. **Async job state overwrite race:** calling `queue.TryEnqueue(workItem)` *before* `jobStore.SaveAsync(..., Queued)` allowed a fast background worker to finish and persist `Completed`, only for the HTTP handler to overwrite it back to `Queued` milliseconds later.
3. **Unauthenticated fault-injection & missing tenant/trace boundaries:** accepting `simulatePrimaryFailure: true` unconditionally in request payloads let any caller trip the primary circuit breaker, and clients lacked `Idempotency-Key`, optional `X-Api-Key` tenant enforcement, and `X-Request-Id`/`X-Trace-Id` correlation headers.

## Decisions

### 1. First-Chunk-Only Resilience Envelope + Pre-Header SSE Buffering

- `FallbackLlmRouter.ProduceStreamAsync` executes **only** enumerator acquisition and the first `MoveNextAsync()` inside Polly's resilience pipeline (respecting upstream `Retry-After` headers via `DelayGenerator`, clamped to `[10 ms, 10 s]`).
- All subsequent chunks stream outside Polly; mid-stream failures terminate the stream with the exception instead of retrying or splicing tokens from another model.
- `GatewayEndpoints` advances to the first chunk *before* writing `200 text/event-stream` headers. Total upstream failure before the first token returns a proper `HTTP 502 Bad Gateway` (`ProblemDetails`), while mid-stream failures emit an explicit SSE `event: error` frame.

### 2. Save-Before-Enqueue + Atomic `Idempotency-Key`

- When `Idempotency-Key` is provided, `IJobStore.TryRegisterIdempotencyKeyAsync` executes atomically (`SET ... NX` with 1-hour TTL in Redis; `ConcurrentDictionary.GetOrAdd` in memory). Duplicate submissions return the original `jobId` without re-enqueueing.
- `Queued` state is persisted **before** calling `queue.TryEnqueue(workItem)`. If the bounded `Channel<T>` is saturated, the pre-saved record is deleted and the caller receives `429 Too Many Requests` (`Retry-After: 2`).

### 3. Production Hardening & Kubernetes Probes

- `GatewayOptions.AllowFaultInjection` defaults to `false` (enabled explicitly only in Development/Compose demo environments).
- `ApiKeyAuthMiddleware` enforces optional `X-Api-Key` / `Bearer` tenant keys on API routes while leaving `/health*`, `/metrics`, and `/swagger*` open for probes and scraping.
- `CorrelationIdMiddleware` propagates `X-Request-Id` and exports OpenTelemetry `X-Trace-Id` on every response.
- `IConnectionMultiplexer` is registered directly in DI for graceful disposal, and health checks split into `/health/live` and `/health/ready` (checking Redis `PING` and ensuring at least one provider circuit breaker is not `Open`).

## Consequences

- Clients no longer risk duplicated tokens on mid-stream disconnects or silent `Queued` overwrites on fast workers.
- Callers submitting retried async requests with `Idempotency-Key` safely receive the original `jobId` instead of paying twice for duplicate LLM completions.
- Production deployments must explicitly opt in if fault-injection endpoints are ever desired in staging/chaos environments.
