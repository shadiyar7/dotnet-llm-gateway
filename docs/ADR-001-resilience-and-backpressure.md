# ADR-001: Polly v8 Resilience Pipelines, Bounded `Channel<T>` Backpressure, and OpenTelemetry Observability

- **Status:** Accepted
- **Date:** 2026-12-25
- **Context:** `dotnet-llm-gateway`

## Context

Production LLM integrations behave very differently from typical internal REST APIs: upstream providers exhibit high and variable time-to-first-token (`TTFT`), frequent HTTP `429` throttling, occasional `5xx` outages, and strict token-based billing. Naive HTTP wrappers cause cascading thread starvation, unbounded memory growth during traffic bursts, and silent cost spikes.

## Decisions

### 1. Per-Provider Polly v8 Resilience Pipelines + Ordered Fallback

Each configured provider (`primary → secondary`) owns an isolated Polly v8 `ResiliencePipeline` ordered from outer to inner:

1. **Token-Bucket Rate Limiter:** prevents flooding a provider already approaching quota limits.
2. **Exponential Retry with Jitter:** retries only transient failures (`429`, `5xx`, `HttpRequestException`, `TimeoutRejectedException`) to prevent thundering-herd spikes. (Skipped cleanly when `MaxRetryAttempts == 0`, honoring Polly v8 validation.)
3. **Circuit Breaker:** tracks failure ratio within a rolling window and emits live state transitions (`0=Closed`, `1=HalfOpen`, `2=Open`) directly to Prometheus via an OpenTelemetry `ObservableGauge`.
4. **Attempt Timeout:** caps slow upstream responses before stalling caller threads.

For streaming requests, fallback to the secondary provider happens **only before the first token is emitted**, ensuring clients never see spliced outputs from two different models.

### 2. Bounded `Channel<T>` Backpressure (Both Streaming and Async Admission)

- **Streaming path:** `FallbackLlmRouter.StreamAsync` bridges provider streams through a bounded `Channel<LlmStreamChunk>` (`FullMode = Wait`, `SingleWriter = true`, `SingleReader = true`) so slow SSE/SignalR clients naturally apply backpressure upstream without unbounded buffering.
- **Async job path:** `POST /api/v1/completions/async` uses non-blocking `Writer.TryWrite(...)` on a bounded `Channel<QueuedCompletionWorkItem>`. When saturated, the gateway immediately returns **`429 Too Many Requests`** with `Retry-After: 2` and increments `llm_gateway_backpressure_rejections_total` rather than exhausting RAM.
- Background execution is bounded by `SemaphoreSlim(WorkerConcurrency)` and persists state in `RedisJobStore` (with automatic `InMemoryJobStore` fallback when no Redis connection string is configured).

### 3. OpenTelemetry Metrics + Prometheus/Grafana Out of the Box

All telemetry uses standard .NET `System.Diagnostics.Metrics.Meter` and `ActivitySource` APIs exported at `/metrics` via `OpenTelemetry.Exporter.Prometheus.AspNetCore`:
- `llm_gateway_ttft_ms` and `llm_gateway_request_duration_ms` histograms
- `llm_gateway_requests_total` (tagged by `provider`, `mode`, `fallback`, `outcome`)
- `llm_gateway_circuit_breaker_state` and `llm_gateway_channel_queue_depth` gauges
- `llm_gateway_tokens_total` and `llm_gateway_cost_usd_total` counters
- `llm_gateway_backpressure_rejections_total` counter

### 4. Deterministic Zero-Key Mock Providers

`MockLlmProvider` simulates realistic TTFT, chunk cadence, and deterministic fault injection (`SimulatePrimaryFailure: true`) so streaming, fallback, circuit breakers, and `k6` load tests run reproducibly with zero paid API keys.

## Alternatives Considered

- **Global shared circuit breaker:** rejected because a single failing primary would block traffic to healthy fallback providers.
- **Unbounded `ConcurrentQueue<T>` / `Channel.CreateUnbounded`:** rejected because traffic spikes silently grow process memory until OOM-kill instead of shedding load early with `429`.
- **Mid-stream fallback after partial tokens:** rejected because concatenating tokens from two models corrupts user-visible responses.

## Consequences

- Callers hitting async burst limits must respect `429` + `Retry-After` backoff.
- Operators get immediate visibility into TTFT regressions, fallback storms, breaker trips, queue depth, and cumulative token spend via the pre-provisioned Grafana dashboard.
