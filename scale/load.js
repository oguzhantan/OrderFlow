import exec from 'k6/execution';
import http from 'k6/http';
import { sleep, fail } from 'k6';
import { Counter, Trend, Rate } from 'k6/metrics';

const profiles = {
  smoke: { vus: 1, duration: '8s' },
  load: { vus: 4, duration: '20s' },
  stress: { stages: [{ duration: '12s', target: 6 }, { duration: '15s', target: 10 }, { duration: '8s', target: 2 }] },
  spike: { stages: [{ duration: '6s', target: 2 }, { duration: '1s', target: 12 }, { duration: '8s', target: 12 }, { duration: '6s', target: 1 }] },
  soak: { vus: 2, duration: '120s' },
  failure: { vus: 3, duration: '100s' }
};
const profile = __ENV.PROFILE || 'smoke';
if (!Object.prototype.hasOwnProperty.call(profiles, profile)) throw new Error('Unknown profile');
export const options = {
  ...profiles[profile], systemTags: ['method','status','name','scenario','expected_response'],
  summaryTrendStats: ['avg','med','p(95)','p(99)','max']
};
const api = 'http://scale-gateway:8080/api';
const latency = new Trend('latency', true);
const elapsed = new Trend('elapsed');
const requests = new Counter('requests');
const flow = new Trend('payment_ms', true);
const paid = new Counter('paid');
const errors = new Rate('errors');
const limited = new Rate('limited');
const unavailable = new Rate('unavailable');
const accepted = new Counter('accepted');
const replicas = [1,2,3].map(i => new Counter('replica_' + i));
function call(path, name, expected, body) {
  const r = http.request(body ? 'POST' : 'GET', api + path, body ? JSON.stringify(body) : null,
    { headers: { 'Content-Type': 'application/json' }, tags: { name }, timeout: '5s' });
  requests.add(1);
  elapsed.add(Date.now() - exec.scenario.startTime);
  latency.add(r.timings.duration);
  errors.add(r.status !== expected);
  limited.add(r.status === 429);
  unavailable.add(r.status === 503);
  const dest = r.headers['X-Replica'];
  if (dest) replicas[Number(dest.slice(-1)) - 1].add(1);
  if (r.status === 429) sleep(Number(r.headers['Retry-After'] || 1));
  return r.status === expected ? r.json() : null;
}
export function setup() {
  const ids = [];
  for (let n = 0; n < 12; n++) {
    const p = http.post(api + '/products', JSON.stringify({name:'Scale-' + n, price:2, stockQuantity:50000}),
        {headers:{'Content-Type':'application/json'}, tags:{name:'seed'}});
    if (p.status !== 201) fail('Seed failed ' + p.status);
    ids.push(p.json('id'));
    sleep(0.1);
  }
  return ids;
}
export default function (ids) {
  const productId = ids[__VU - 1];
  for (let n=0; n<5; n++)
    if (!call('/products/' + productId, 'read', 200)) { sleep(0.1); return; }
  const order = call('/orders', 'reserve', 201, { items: [{productId, quantity:1}] });
  if (!order) { sleep(0.1); return; }
  const path = '/orders/' + order.id;
  const start = Date.now();
  if (!call(path + '/payments/async', 'queue', 202, {outcome:'success'})) return;
  accepted.add(1);
  while (Date.now() - start < 12000) {
    sleep(0.15);
    const state = call(path, 'poll', 200);
    if (state && state.status === 'Paid') {
      flow.add(Date.now() - start);
      paid.add(1);
      return;
    }
  }
}
export function handleSummary(data) {
  const v = (m,k='count') => data.metrics[m]?.values[k] || 0;
  const result = {profile, requests:v('requests'), rps:1000*v('requests')/v('elapsed','max'),
    p50:v('latency','med'), p95:v('latency','p(95)'), p99:v('latency','p(99)'),
    error:100*v('errors','rate'), http429:100*v('limited','rate'), http503:100*v('unavailable','rate'),
    accepted:v('accepted'), paid:v('paid'), paidRate:1000*v('paid')/v('elapsed','max'), payment95:v('payment_ms','p(95)'),
    o1:v('replica_1'),o2:v('replica_2'),o3:v('replica_3')};
  return {stdout:'RESULT ' + JSON.stringify(result) + '\n'};
}
