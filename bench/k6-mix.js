// Docker phase D6: max-RPS search on the compose stack (SQL Server, test mode), docs/docker-phase.md.
// Constant arrival rate for 20 s; read the highest RATE with p99 < 250 ms, 0 5xx and 0 dropped iterations.
// The mix is the read side of a normal day (writes are measured by the stampede, scripts/measure_race.py):
//   35 % events list, 25 % availability, 20 % event, 10 % /me, 10 % my bookings.
// setup() creates POOL members of the seed org through /__test__/users (prefix per run), so each
// token stays under the contract's 120/min per-user quota: a 429 counts as a failure here.
// Test mode accepts loopback Host names only, so requests carry Host: localhost.
//   docker run --rm -i --memory 512m --network aforo-l02_default -e RATE=500 -e PREFIX=r500 \
//     grafana/k6:1.8.3@sha256:2cd9cd09e4119340a122aaf06f30cf3009c19db23b87954909fba0d3eda58e08 run - < bench/k6-mix.js
import http from "k6/http";
import { check } from "k6";
import exec from "k6/execution";

const RATE = Number(__ENV.RATE || 200);
const BASE = __ENV.BASE || "http://api:8080";
const ORG = __ENV.ORG || "a35371ea-7ea7-5fdc-8683-300fcba5912f"; // northwind (seed v1)
const POOL = Number(__ENV.POOL || 1000);
const HOST = { Host: "localhost" };

export const options = {
  setupTimeout: "120s",
  scenarios: {
    mix: { executor: "constant-arrival-rate", rate: RATE, timeUnit: "1s", duration: "20s",
           preAllocatedVUs: 100, maxVUs: 600 },
  },
  summaryTrendStats: ["med", "p(95)", "p(99)", "max"],
};

export function setup() {
  const r = http.post(`${BASE}/__test__/users`,
    JSON.stringify({ orgId: ORG, count: POOL, emailPrefix: __ENV.PREFIX || `k6-${RATE}` }),
    { headers: { ...HOST, "Content-Type": "application/json" }, timeout: "110s" });
  if (r.status !== 201) throw new Error(`test users: ${r.status} ${r.body}`);
  const tokens = r.json("users").map((u) => u.accessToken);
  const list = http.get(`${BASE}/api/v1/orgs/${ORG}/events?status=published`,
    { headers: { ...HOST, Authorization: `Bearer ${tokens[0]}` } });
  const events = list.json("data").map((e) => e.id);
  return { tokens, events };
}

export default function (data) {
  const i = exec.scenario.iterationInTest;
  const headers = { ...HOST, Authorization: `Bearer ${data.tokens[i % data.tokens.length]}` };
  const ev = data.events[i % data.events.length];
  const p = (i * 7) % 20; // deterministic spread over the mix
  let url;
  if (p < 7) url = `${BASE}/api/v1/orgs/${ORG}/events`;
  else if (p < 12) url = `${BASE}/api/v1/orgs/${ORG}/events/${ev}/availability`;
  else if (p < 16) url = `${BASE}/api/v1/orgs/${ORG}/events/${ev}`;
  else if (p < 18) url = `${BASE}/api/v1/me`;
  else url = `${BASE}/api/v1/orgs/${ORG}/me/bookings`;
  const r = http.get(url, { headers, tags: { name: url.replace(ORG, ":org").replace(ev, ":event") } });
  check(r, { "200": (res) => res.status === 200, "not 5xx": (res) => res.status < 500 });
}
