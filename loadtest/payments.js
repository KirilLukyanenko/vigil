// k6 load test for POST /payments: ramps to a target request rate, checks idempotency under load and samples
// the time to decision. Thresholds are the SLOs of docs/architecture.md section 6. Run it as described in
// loadtest/README.md.
//
// Environment (all optional):
//   BASE_URL        payments API, default http://localhost:8080
//   TARGET_RPS      requests per second to reach and hold, default 300 (the SLO load)
//   RAMP            ramp-up duration, default 2m
//   HOLD            duration at TARGET_RPS, default 5m
//   REPLAY_RATIO    fraction of requests that resend an earlier key and body, default 0.05
//   DECISION_SAMPLE fraction of new payments polled until their final state, default 0.01
//   AUTH_TOKEN      bearer token, once the API requires JWT (docs/architecture.md section 7)

import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Counter, Rate, Trend } from 'k6/metrics';

const BASE_URL = (__ENV.BASE_URL || 'http://localhost:8080').replace(/\/+$/, '');
const TARGET_RPS = parseInt(__ENV.TARGET_RPS || '300', 10);
const RAMP = __ENV.RAMP || '2m';
const HOLD = __ENV.HOLD || '5m';
const REPLAY_RATIO = parseFloat(__ENV.REPLAY_RATIO || '0.05');
const DECISION_SAMPLE = parseFloat(__ENV.DECISION_SAMPLE || '0.01');

// A replay must return exactly what the first call returned (same key + same body = same response).
const idempotencyMismatches = new Counter('idempotency_mismatches');
const replays = new Counter('idempotency_replays');
// Accept to Completed/Rejected for payments outside the review band, seen by polling (100 ms granularity).
const timeToDecision = new Trend('time_to_decision', true);
const decisionTimeouts = new Rate('decision_timeouts');

export const options = {
  scenarios: {
    payments: {
      // Open model: requests arrive at the configured rate whether or not the system keeps up, so a slow
      // system shows up as latency and dropped iterations instead of a politely lower load.
      executor: 'ramping-arrival-rate',
      startRate: Math.max(1, Math.floor(TARGET_RPS / 10)),
      timeUnit: '1s',
      preAllocatedVUs: Math.max(20, Math.ceil(TARGET_RPS * 0.2)),
      maxVUs: Math.max(100, TARGET_RPS * 2),
      stages: [
        { target: TARGET_RPS, duration: RAMP },
        { target: TARGET_RPS, duration: HOLD },
        { target: 0, duration: '30s' },
      ],
    },
  },
  thresholds: {
    // SLO: POST /payments p99 < 150 ms at 300 requests/s.
    'http_req_duration{name:POST /payments}': ['p(99)<150'],
    'http_req_failed{name:POST /payments}': ['rate<0.001'],
    // SLO: time to decision p99 < 2 s for non-review payments.
    time_to_decision: ['p(99)<2000'],
    decision_timeouts: ['rate<0.01'],
    idempotency_mismatches: ['count==0'],
    // The target rate was actually offered: no iteration was skipped for lack of VUs.
    dropped_iterations: ['count==0'],
    checks: ['rate>0.999'],
  },
  summaryTrendStats: ['avg', 'p(50)', 'p(95)', 'p(99)', 'max'],
};

function headers(key) {
  const h = { 'Content-Type': 'application/json', 'Idempotency-Key': key };
  if (__ENV.AUTH_TOKEN) h.Authorization = `Bearer ${__ENV.AUTH_TOKEN}`;
  return h;
}

// The payments service lists the seeded demo accounts; the ledger opened each customer with 1,000,000.00 PLN.
export function setup() {
  const res = http.get(`${BASE_URL}/accounts/demo`, { tags: { name: 'GET /accounts/demo' } });
  if (res.status !== 200) fail(`GET /accounts/demo returned ${res.status}: is the payments API at ${BASE_URL}?`);
  const demo = res.json();
  if (!demo.customers || demo.customers.length === 0 || !demo.merchants || demo.merchants.length === 0) {
    fail('GET /accounts/demo returned no customers or merchants: is the ledger seeding demo accounts?');
  }
  return { customers: demo.customers, merchants: demo.merchants, currency: demo.currency || 'PLN' };
}

const pick = (list) => list[Math.floor(Math.random() * list.length)];

// Per-VU memory of the last accepted request, replayed later with the same key and body. Replaying from a
// different moment (and connection) than the original is closer to a real client retry than an instant repeat.
let last = null;

export default function (data) {
  if (last !== null && Math.random() < REPLAY_RATIO) {
    replay(last);
    return;
  }

  const key = crypto.randomUUID();
  const body = JSON.stringify({
    payerAccountId: pick(data.customers),
    payeeAccountId: pick(data.merchants),
    // 1.00 to 500.00: at 300/s for 7 minutes the 200 demo customers spend well under their balance.
    amountMinor: 100 + Math.floor(Math.random() * 49900),
    currency: data.currency,
    memo: `k6 ${__VU}-${__ITER}`,
  });
  const res = http.post(`${BASE_URL}/payments`, body, { headers: headers(key), tags: { name: 'POST /payments' } });
  const ok = check(res, {
    'accepted (202)': (r) => r.status === 202,
    'has paymentId': (r) => r.status !== 202 || !!r.json('paymentId'),
  });
  if (!ok) return;

  last = { key, body, status: res.status, response: res.body };
  if (Math.random() < DECISION_SAMPLE) waitForDecision(res.json('paymentId'), Date.now() - res.timings.duration);
}

function replay(original) {
  replays.add(1);
  const res = http.post(`${BASE_URL}/payments`, original.body, {
    headers: headers(original.key),
    tags: { name: 'POST /payments', replay: 'true' },
  });
  const same = check(res, {
    'replay: same status': (r) => r.status === original.status,
    'replay: same body': (r) => r.body === original.response,
    'replay: marked as replayed': (r) => r.headers['Idempotent-Replayed'] === 'true',
  });
  if (!same) idempotencyMismatches.add(1);
}

// Polls GET /payments/{id} until Completed or Rejected. Payments routed to review are left out: their decision
// waits for an analyst or the agent and is not covered by the 2 s SLO.
function waitForDecision(id, sentAt) {
  const deadline = Date.now() + 10000;
  while (Date.now() < deadline) {
    sleep(0.1);
    const res = http.get(`${BASE_URL}/payments/${id}`, {
      headers: __ENV.AUTH_TOKEN ? { Authorization: `Bearer ${__ENV.AUTH_TOKEN}` } : {},
      tags: { name: 'GET /payments/{id}' },
    });
    if (res.status !== 200) continue;
    const status = res.json('status');
    if (status === 'Completed' || status === 'Rejected') {
      timeToDecision.add(Date.now() - sentAt);
      decisionTimeouts.add(false);
      return;
    }
    if (status === 'InReview') return;
  }
  decisionTimeouts.add(true);
}
