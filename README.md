# .NET 8 LLM Gateway

[![CI](https://github.com/shadiyar7/dotnet-llm-gateway/actions/workflows/ci.yml/badge.svg)](https://github.com/shadiyar7/dotnet-llm-gateway/actions/workflows/ci.yml)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![Polly v8](https://img.shields.io/badge/Polly-v8-orange)
![OpenTelemetry](https://img.shields.io/badge/OpenTelemetry-Prometheus%20%2B%20Grafana-F46800)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

A production-style **AI / LLM Gateway** built with **C# / .NET 8** and ASP.NET Core Minimal APIs. It provides a unified OpenAI-compatible interface over multiple LLM providers with **SSE and SignalR streaming**, **Polly v8 per-provider resilience pipelines** (rate limit → retry with jitter → circuit breaker → timeout), **ordered fallback chains**, **bounded `Channel<T>` backpressure**, **token/USD cost accounting**, and **OpenTelemetry + Prometheus + Grafana** observability out of the box.

> **Zero-key quick start:** Runs end-to-end with `docker compose up --build` using deterministic `MockLlmProvider` instances that simulate realistic TTFT, chunk streaming, and fault injection (`simulatePrimaryFailure: true`). Real **OpenAI-compatible** and **Anthropic** adapters activate via environment variables.

---

## Problem Statement

Calling LLM APIs directly from product services causes four recurring production failures:

1. **Latency & rate-limit cascades:** slow upstream TTFT and `HTTP 429` bursts tie up worker threads and fail user requests.
2. **Vendor lock-in & outages:** switching between OpenAI-compatible endpoints and Anthropic—or failing over cleanly—scatters retry logic across services.
3. **Unbounded memory under burst traffic:** queuing async AI jobs in unbounded queues leads to OOM kills during spikes instead of controlled load shedding.
4. **Blind operations:** teams lack per-provider visibility into `TTFT`, circuit-breaker state, fallback frequency, queue depth, and cumulative USD token spend.

---

## Architecture

```mermaid
flowchart LR
    Client["Client / Web UI / k6"]

    subgraph Gateway[".NET 8 LLM Gateway (:8080)"]
        API["Minimal APIs\nPOST /api/v1/chat/completions\nPOST /api/v1/completions/async"]
        Hub["SignalR Hub\n/hubs/llm-stream"]
        Router["FallbackLlmRouter\nOrdered Chain + Stream Channel<T>"]
        Polly["Polly v8 Pipelines\nRateLimit → Retry+Jitter → Breaker → Timeout"]
        Queue["Bounded Channel<T>\nTryWrite → 429 Retry-After"]
        Worker["CompletionWorkerService\nSemaphoreSlim Concurrency"]
        OTel["OpenTelemetry Meter & ActivitySource\n/metrics"]
    end

    Primary["Primary Provider\n(Mock / OpenAI-compatible)"]
    Secondary["Secondary Provider\n(Mock / Anthropic)"]
    Redis[("Redis 7\nJob Store (TTL 1h)")]
    Prom["Prometheus :9090"]
    Grafana["Grafana :3000\nPre-provisioned Dashboard"]

    Client -->|"JSON / SSE"| API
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
    API -->|"GET status"| Redis

    OTel --> Prom --> Grafana
```

---

## Key Engineering Decisions

See [docs/ADR-001-resilience-and-backpressure.md](docs/ADR-001-resilience-and-backpressure.md) for trade-offs and alternatives considered.

- **Per-Provider Polly v8 Pipelines:** each provider owns an isolated `TokenBucketRateLimiter` → exponential retry with jitter → circuit breaker (reporting `0=Closed`, `1=HalfOpen`, `2=Open` to Prometheus) → attempt timeout.
- **Safe Pre-First-Token Streaming Fallback:** streaming responses bridge through a bounded `Channel<LlmStreamChunk>` and fall back to the secondary provider only if the primary fails *before* emitting the first token—never splicing tokens from two models.
- **Explicit Load Shedding (`429 Retry-After`):** async jobs enter a bounded `Channel<QueuedCompletionWorkItem>` via non-blocking `TryWrite`. When saturated, callers receive `HTTP 429 Too Many Requests` (`Retry-After: 2`) and `llm_gateway_backpressure_rejections_total` increments.
- **Observability First:** exports `llm_gateway_ttft_ms`, `llm_gateway_request_duration_ms`, `llm_gateway_requests_total`, `llm_gateway_circuit_breaker_state`, `llm_gateway_tokens_total`, `llm_gateway_cost_usd_total`, and `llm_gateway_channel_queue_depth` directly to a pre-provisioned Grafana dashboard.
- **Automatic Store Fallback:** uses `RedisJobStore` when `Gateway__RedisConnectionString` is configured and falls back cleanly to `InMemoryJobStore` for local/unit runs.

---

## Quick Start

### 1. Launch Full Stack (Gateway + Redis + Prometheus + Grafana)

```bash
docker compose up --build -d
docker compose ps
```

Endpoints:
- **Gateway API & Swagger:** `http://localhost:8080/swagger`
- **Health & Breaker Status:** `http://localhost:8080/health` and `/api/v1/providers/status`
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

### 3. Enable Real LLM Providers (optional)

Copy `.env.example` and configure `PRIMARY_PROVIDER_TYPE=OpenAiCompatible` / `SECONDARY_PROVIDER_TYPE=Anthropic` with your API keys.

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

Response (`X-Provider-Used: primary`, `X-Fallback-Occurred: false`, `X-TTFT-Ms: 15.56`):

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

Set `"simulatePrimaryFailure": true` to deterministically trigger a primary HTTP `429` and verify seamless failover to `secondary` (`X-Fallback-Occurred: true`). Set `"stream": true` for OpenAI-compatible SSE (`data: {...}` → `data: [DONE]`), or connect via SignalR at `/hubs/llm-stream` calling `StreamCompletion`.

---

## Measured Local `k6` Benchmarks

Measured directly against the live 4-container Docker Compose stack (`scripts/benchmark.js`):

- **Hardware & Runtime:** Apple M1 Pro, 16 GB RAM, OrbStack Docker (ARM64), .NET 8.0 Release, Mock providers (`15 ms` simulated primary TTFT), Redis 7 job store.

| Metric / Scenario | Measured Result |
| :--- | :--- |
| Total HTTP requests (17s, 3 scenarios) | **5,646 requests** (**332.06 req/s** overall), **0.00% errors** |
| All `k6` functional & SLA checks | **10,941 / 10,941 passed (100.00%)** |
| Steady completions (`10 VUs × 10s`) | **5,275 completions** (~**527 req/s**), **p50 = 17.94 ms**, **p95 = 23.79 ms** |
| Gateway-measured `TTFT` (`X-TTFT-Ms`) | **avg = 16.72 ms**, **p50 = 16.27 ms**, **p90 = 18.62 ms**, **p95 = 20.69 ms** |
| Primary-429 fallback (`simulatePrimaryFailure: true`) | **10 / 10 (100%)** routed to `secondary` (`X-Fallback-Occurred: true`) |
| Async burst (`120 req/s × 3s` → Redis `Channel<T>`) | **361 / 361 accepted (`HTTP 202`)** drained by 4 concurrent workers |
| Prometheus scrape target & Grafana provisioning | Target **`up`**, dashboard `dotnet-llm-gateway-overview` auto-loaded |

*(Run yourself: `k6 run -e BASE_URL=http://127.0.0.1:8080 scripts/benchmark.js`.)*

---

## Testing & CI

```bash
dotnet restore
dotnet format --verify-no-changes --no-restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build --verbosity normal
```

- **Unit tests (9):** Polly fallback & circuit-breaker opening, streaming fallback before first token, bounded `Channel<T>` saturation rejection & worker draining, pricing math, OpenAI/Anthropic HTTP adapters via stub `HttpMessageHandler`.
- **Integration tests (6):** `WebApplicationFactory<Program>` verifying `/health`, JSON + fallback headers, SSE `[DONE]`, async `202` → `Completed`, SignalR `HubConnection` streaming, Prometheus `/metrics`, plus a live **`Testcontainers.Redis`** test verifying `RedisJobStore` persistence.
- **CI:** [.github/workflows/ci.yml](.github/workflows/ci.yml) runs `dotnet format --verify-no-changes`, `Release` build (`TreatWarningsAsErrors=true`), all xUnit + Testcontainers tests, and `docker compose build`.

## License

[MIT](LICENSE) © 2026 Shadiyar Alakhan
