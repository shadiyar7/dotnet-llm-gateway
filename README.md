# .NET 8 LLM Gateway

[![CI](https://github.com/shadiyar7/dotnet-llm-gateway/actions/workflows/ci.yml/badge.svg)](https://github.com/shadiyar7/dotnet-llm-gateway/actions/workflows/ci.yml)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![Polly v8](https://img.shields.io/badge/Polly-v8-orange)
![OpenTelemetry](https://img.shields.io/badge/OpenTelemetry-Prometheus%20%2B%20Grafana-F46800)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

A production-style **AI / LLM Gateway** built with **C# / .NET 8** and ASP.NET Core Minimal APIs. It provides a unified OpenAI-compatible interface over multiple LLM providers with **SSE and SignalR streaming**, **Polly v8 per-provider resilience pipelines** (rate limit → retry with jitter & `Retry-After` → circuit breaker → timeout), **ordered fallback chains**, **bounded `Channel<T>` backpressure**, **atomic `Idempotency-Key` deduplication**, **optional API-key tenant auth**, **correlation/trace IDs**, **token/USD cost accounting**, and **OpenTelemetry + Prometheus + Grafana** observability out of the box.

> **Zero-key quick start:** Runs end-to-end with `docker compose up --build` using deterministic `MockLlmProvider` instances that simulate realistic TTFT, chunk streaming, and gated fault injection (`AllowFaultInjection=true` in Compose/Development, `false` by default). Real **OpenAI-compatible** and **Anthropic** adapters activate via environment variables.

---

## Problem Statement

Calling LLM APIs directly from product services causes four recurring production failures:

1. **Latency & rate-limit cascades:** slow upstream TTFT and `HTTP 429` bursts tie up worker threads and fail user requests.
2. **Vendor lock-in & streaming corruption:** naive retries around full SSE streams splice duplicate tokens from restarted responses into the same client stream.
3. **Unbounded memory & duplicate spend under burst traffic:** unbounded queues lead to OOM kills during spikes, and client retries without idempotency keys trigger duplicate paid LLM calls.
4. **Blind operations:** teams lack per-provider visibility into `TTFT`, circuit-breaker state, fallback frequency, queue depth, `429` rejections, trace correlation, and cumulative USD token spend.

---

## Architecture

```mermaid
flowchart LR
    Client["Client / Web UI / k6"]

    subgraph Gateway[".NET 8 LLM Gateway (:8080)"]
        MW["Middleware\nCorrelationId (X-Request-Id / X-Trace-Id)\nOptional ApiKeyAuth (X-Tenant-Id)"]
        API["Minimal APIs\nPOST /api/v1/chat/completions\nPOST /api/v1/completions/async\n/health/live · /health/ready"]
        Hub["SignalR Hub\n/hubs/llm-stream"]
        Router["FallbackLlmRouter\nFirst-Chunk-Only Polly + Stream Channel<T>"]
        Polly["Polly v8 Pipelines\nRateLimit → Retry(Jitter/Retry-After) → Breaker → Timeout"]
        Queue["Bounded Channel<T>\nSave-Before-Enqueue → TryWrite → 429 Retry-After"]
        Worker["CompletionWorkerService\nSemaphoreSlim Concurrency"]
        OTel["OpenTelemetry Meter & ActivitySource\n/metrics"]
    end

    Primary["Primary Provider\n(Mock / OpenAI-compatible)"]
    Secondary["Secondary Provider\n(Mock / Anthropic)"]
    Redis[("Redis 7\nJob Store + SET NX Idempotency")]
    Prom["Prometheus :9090"]
    Grafana["Grafana :3000\nPre-provisioned Dashboard"]

    Client -->|"JSON / SSE"| MW --> API
    Client -->|"WebSocket"| Hub
    API --> Router
    Hub --> Router
    Router --> Polly
    Polly --> Primary
    Polly -.->|"429 / 5xx / breaker open\n(before first token)"| Secondary

    API -->|"HTTP 202 / 429"| Queue
    Queue --> Worker
    Worker --> Router
    Worker --> Redis
    API -->|"SET NX / GET status"| Redis

    OTel --> Prom --> Grafana
```

---

## Key Engineering Decisions

Architecture rationale, alternatives, and trade-offs are documented in:
- [docs/ADR-001-resilience-and-backpressure.md](docs/ADR-001-resilience-and-backpressure.md)
- [docs/ADR-002-streaming-retry-and-idempotency.md](docs/ADR-002-streaming-retry-and-idempotency.md)

Highlights:
- **Per-Provider Polly v8 Pipelines:** isolated `TokenBucketRateLimiter` → exponential retry with jitter (honoring upstream `Retry-After` headers clamped to `[10 ms, 10 s]`) → circuit breaker (`0=Closed`, `1=HalfOpen`, `2=Open` exported to Prometheus) → attempt timeout.
- **First-Chunk-Only Streaming Retry & Clean SSE Semantics:** Polly wraps only stream acquisition and the first chunk. Mid-stream drops never restart or splice duplicate tokens. Total failure before the first token returns `HTTP 502` (`ProblemDetails`); mid-stream failures emit SSE `event: error`.
- **Save-Before-Enqueue + Atomic `Idempotency-Key`:** `Queued` state is persisted before `TryWrite`, eliminating the fast-worker overwrite race. Optional `Idempotency-Key` uses Redis `SET NX` (or `ConcurrentDictionary.GetOrAdd`) to deduplicate retries safely.
- **Explicit Load Shedding (`429 Retry-After`):** when the bounded `Channel<T>` fills up, the pre-saved record is deleted, `llm_gateway_backpressure_rejections_total` increments, and callers receive `HTTP 429` (`Retry-After: 2`).
- **Production Hardening:** `AllowFaultInjection` defaults to `false`; optional `ApiKeyAuthMiddleware` enforces per-tenant `X-Api-Key`/`Bearer` tokens; `CorrelationIdMiddleware` stamps `X-Request-Id` and `X-Trace-Id`; `IConnectionMultiplexer` is DI-managed; Kubernetes probes live at `/health/live` and `/health/ready` (Redis `PING` + healthy provider check).

---

## Quick Start

### 1. Launch Full Stack (Gateway + Redis + Prometheus + Grafana)

```bash
docker compose up --build -d
docker compose ps
```

Endpoints:
- **Gateway API & Swagger:** `http://localhost:8080/swagger`
- **Health Probes:** `/health`, `/health/live`, `/health/ready`, `/api/v1/providers/status`
- **Prometheus Metrics:** `http://localhost:8080/metrics`
- **Prometheus UI:** `http://localhost:9090`
- **Grafana Dashboard (`admin` / `admin`):** `http://localhost:3000` (auto-provisioned: *DOTNET LLM Gateway — Latency, Resilience & Cost*)

If default host ports are occupied, override them inline:

```bash
GATEWAY_PORT=18080 REDIS_PORT=26380 PROMETHEUS_PORT=19090 GRAFANA_PORT=13000 \
docker compose up --build -d
```

### 2. Try SSE Streaming & Automatic Fallback

```bash
./scripts/demo_stream.sh
```

### 3. Enable Real LLM Providers / API Key Auth (optional)

Copy `.env.example` and configure `PRIMARY_PROVIDER_TYPE=OpenAiCompatible` / `SECONDARY_PROVIDER_TYPE=Anthropic`, `ALLOW_FAULT_INJECTION=false`, and `Gateway__Auth__RequireApiKey=true` with `Gateway__Auth__ApiKeys__<key>=<tenantId>`.

### 4. Tear Down

```bash
docker compose down -v
```

---

## API Examples

### Completion (`POST /api/v1/chat/completions`)

```json
{
  "messages": [{ "role": "user", "content": "Summarize Polly v8" }],
  "stream": false
}
```

Response headers include `X-Provider-Used`, `X-Fallback-Occurred`, `X-TTFT-Ms`, `X-Estimated-Cost-Usd`, `X-Request-Id`, `X-Trace-Id` (and `X-Tenant-Id` when API-key auth is enabled):

```json
{
  "id": "chatcmpl-720619056e3549aaa4fff3d6aa2ae7be",
  "object": "chat.completion",
  "created": 1798201076,
  "model": "mock-fast",
  "provider": "primary",
  "fallbackOccurred": false,
  "ttftMs": 15.56,
  "totalDurationMs": 15.56,
  "choices": [
    {
      "index": 0,
      "message": {
        "role": "assistant",
        "content": "[primary] Processed request smoothly with resilience and streaming backpressure enabled. Prompt summary: Summarize Polly v8"
      },
      "finishReason": "stop"
    }
  ],
  "usage": {
    "promptTokens": 10,
    "completionTokens": 31,
    "totalTokens": 41,
    "estimatedCostUsd": 0.00001030
  }
}
```

When `AllowFaultInjection` is enabled, pass `"simulatePrimaryFailure": true` to deterministically simulate a primary HTTP `429` and verify seamless failover to `secondary`. For async deduplication, send `Idempotency-Key: <unique-id>` to `POST /api/v1/completions/async`.

---

## Measured Local `k6` Benchmarks

Measured directly against the live 4-container Docker Compose stack (`scripts/benchmark.js`):

- **Hardware & Runtime:** Apple M1 Pro, 16 GB RAM, OrbStack Docker (ARM64), .NET 8.0 Release, Mock providers (`15 ms` simulated primary TTFT), Redis 7 job store (`AsyncQueueCapacity=16`, `WorkerConcurrency=4`).

| Metric / Scenario | Measured Result |
| :--- | :--- |
| Total HTTP requests (17s, 3 scenarios) | **6,728 requests** (**395.71 req/s** overall) |
| All `k6` functional & SLA checks | **12,115 / 12,115 passed (100.00%)** |
| Steady completions (`10 VUs × 10s`) | **p50 = 17.90 ms**, **p95 = 23.01 ms** (`0%` failed) |
| Gateway-measured `TTFT` (`X-TTFT-Ms`) | **avg = 16.90 ms**, **p50 = 16.41 ms**, **p90 = 18.75 ms**, **p95 = 21.09 ms** |
| Primary-429 fallback (`simulatePrimaryFailure: true`) | **10 / 10 (100%)** routed to `secondary` (`X-Fallback-Occurred: true`) |
| Async burst (`450 req/s × 3s` → 16-slot `Channel<T>`) | **720 accepted (`HTTP 202`)** · **631 load-shed (`HTTP 429`)** — exact match with `llm_gateway_backpressure_rejections_total = 631` |
| Prometheus & Grafana live PromQL audit | All 6 dashboard panels verified returning live series (`llm_gateway_cost_usd_total_usd_total`, TTFT/latency histograms, breaker state, tokens, queue depth, 429 rate) |

*(Run yourself: `k6 run -e BASE_URL=http://127.0.0.1:8080 scripts/benchmark.js`.)*

---

## Testing & CI

```bash
dotnet restore
dotnet format --verify-no-changes --no-restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build --verbosity normal
```

- **Unit tests (13):** Polly fallback & circuit-breaker opening, **mid-stream failure no-retry / no-token-splicing**, `AllowFaultInjection=false` enforcement, `CancellationToken` propagation, bounded `Channel<T>` saturation & worker draining, pricing math, OpenAI JSON + **SSE + `Retry-After` parsing**, Anthropic headers + SSE.
- **Integration tests (11):** `WebApplicationFactory<Program>` verifying `/health`, `/health/live`, `/health/ready`, `X-Request-Id`/`X-Trace-Id`, API-key tenant auth (`401`/`200` + `X-Tenant-Id`), fault-injection gate, JSON + fallback headers, SSE `[DONE]`, async `202` → `Completed`, **`Idempotency-Key` deduplication**, **real `HTTP 429 + Retry-After` backpressure**, SignalR `HubConnection` streaming, Prometheus `/metrics`, plus live **`Testcontainers.Redis`** verifying save/get/delete, `PingAsync` health, and atomic `SET NX` idempotency.
- **CI:** [.github/workflows/ci.yml](.github/workflows/ci.yml) runs `dotnet format --verify-no-changes`, `Release` build (`TreatWarningsAsErrors=true`), all 24 xUnit + Testcontainers tests, and `docker compose build`.

## License

[MIT](LICENSE) © 2026 Shadiyar Alakhan
