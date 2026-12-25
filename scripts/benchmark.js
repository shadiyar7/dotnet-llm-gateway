import http from "k6/http";
import { check } from "k6";
import { Counter, Trend } from "k6/metrics";

const BASE_URL = __ENV.BASE_URL || "http://127.0.0.1:8080";

const ttftTrend = new Trend("gateway_ttft_ms", true);
const fallbackSuccesses = new Counter("gateway_fallback_successes");
const backpressure429 = new Counter("gateway_backpressure_429");
const async202 = new Counter("gateway_async_202");

export const options = {
  scenarios: {
    steady_completions: {
      executor: "constant-vus",
      vus: 10,
      duration: "10s",
      exec: "steadyCompletion",
    },
    fallback_checks: {
      executor: "per-vu-iterations",
      vus: 2,
      iterations: 5,
      startTime: "11s",
      exec: "fallbackCompletion",
    },
    backpressure_burst: {
      executor: "constant-arrival-rate",
      rate: 450,
      timeUnit: "1s",
      duration: "3s",
      preAllocatedVUs: 80,
      maxVUs: 120,
      startTime: "14s",
      exec: "asyncBurst",
    },
  },
  thresholds: {
    "http_req_duration{scenario:steady_completions}": ["p(95)<200"],
    gateway_fallback_successes: ["count>=10"],
    gateway_async_202: ["count>=1"],
    gateway_backpressure_429: ["count>=1"],
  },
};

const JSON_HEADERS = { headers: { "Content-Type": "application/json" } };

export function steadyCompletion() {
  const payload = JSON.stringify({
    messages: [{ role: "user", content: "Summarize resilience patterns in .NET 8" }],
    stream: false,
  });

  const res = http.post(`${BASE_URL}/api/v1/chat/completions`, payload, JSON_HEADERS);
  check(res, {
    "steady status is 200": (r) => r.status === 200,
    "steady has provider header": (r) => Boolean(r.headers["X-Provider-Used"]),
  });

  const ttftHeader = res.headers["X-Ttft-Ms"] || res.headers["X-TTFT-Ms"];
  if (ttftHeader) {
    const parsed = parseFloat(ttftHeader);
    if (!Number.isNaN(parsed)) {
      ttftTrend.add(parsed);
    }
  }
}

export function fallbackCompletion() {
  const payload = JSON.stringify({
    messages: [{ role: "user", content: "Test automatic fallback from primary 429" }],
    stream: false,
    simulatePrimaryFailure: true,
  });

  const res = http.post(`${BASE_URL}/api/v1/chat/completions`, payload, JSON_HEADERS);
  const ok = check(res, {
    "fallback status is 200": (r) => r.status === 200,
    "fallback header is true": (r) =>
      (r.headers["X-Fallback-Occurred"] || "").toLowerCase() === "true",
    "fallback used secondary": (r) =>
      (r.headers["X-Provider-Used"] || "").toLowerCase() === "secondary",
  });
  if (ok) {
    fallbackSuccesses.add(1);
  }
}

export function asyncBurst() {
  const payload = JSON.stringify({
    messages: [{ role: "user", content: "Burst admission test against bounded Channel<T>" }],
  });

  const res = http.post(`${BASE_URL}/api/v1/completions/async`, payload, JSON_HEADERS);
  if (res.status === 202) {
    async202.add(1);
  } else if (res.status === 429) {
    backpressure429.add(1);
  }
  check(res, {
    "async burst returns 202 or 429": (r) => r.status === 202 || r.status === 429,
  });
}
