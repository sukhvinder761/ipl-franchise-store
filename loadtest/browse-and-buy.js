// Normal traffic mix: most shoppers browse and search, some add to cart, fewer check out.
// Measures latency and throughput of the whole path. Against Cosmos DB, read the RU cost per operation from the
// store.cosmos.request_charge metric (Application Insights / OTLP) for the same run.
//
//   k6 run -e BASE_URL=http://localhost:5080/api/v1 loadtest/browse-and-buy.js
import http from 'k6/http';
import { check, sleep } from 'k6';

const BASE = __ENV.BASE_URL || 'http://localhost:5080/api/v1';
const PEAK_VUS = Number(__ENV.PEAK_VUS || 50);

export const options = {
  scenarios: {
    shoppers: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '20s', target: PEAK_VUS },
        { duration: '40s', target: PEAK_VUS },
        { duration: '10s', target: 0 },
      ],
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    'http_req_duration{name:list}': ['p(95)<300'],
    'http_req_duration{name:checkout}': ['p(95)<1000'],
  },
};

const FRANCHISES = ['Mumbai Indians', 'Chennai Super Kings', 'Royal Challengers Bengaluru', 'Kolkata Knight Riders', 'Delhi Capitals',
  'Punjab Kings', 'Rajasthan Royals', 'Sunrisers Hyderabad', 'Gujarat Titans', 'Lucknow Super Giants'];
const json = { 'Content-Type': 'application/json' };
const id = (prefix) => `${prefix}-${__VU}-${__ITER}-${Date.now().toString(36)}`;
// Business rejections (sold out, price changed) are expected outcomes, not failures.
const expected = http.expectedStatuses(200, 201, 409);

export default function () {
  const user = { 'X-Demo-User': `shopper-${__VU}-${__ITER}`.slice(0, 40) };
  const franchise = FRANCHISES[Math.floor(Math.random() * FRANCHISES.length)];

  const list = http.get(`${BASE}/products?pageSize=12`, { headers: user, tags: { name: 'list' } });
  check(list, { 'list 200': (r) => r.status === 200 });
  const filtered = http.get(`${BASE}/products?franchise=${encodeURIComponent(franchise)}&pageSize=12`, { headers: user, tags: { name: 'search' } });
  sleep(Math.random());

  if (Math.random() > 0.4) return; // 60% only browse

  const items = filtered.status === 200 ? filtered.json().items.filter((p) => p.stockQuantity > 0) : [];
  if (items.length === 0) return;
  const product = items[Math.floor(Math.random() * items.length)];
  http.get(`${BASE}/products/${product.id}`, { headers: user, tags: { name: 'detail' } });

  http.put(`${BASE}/cart/items/${product.id}`, JSON.stringify({ quantity: 1 }),
    { headers: { ...json, ...user, 'Idempotency-Key': id('add') }, tags: { name: 'add_to_cart' }, responseCallback: expected });
  sleep(Math.random());

  if (Math.random() > 0.5) return; // half of carts are abandoned

  const cart = http.get(`${BASE}/cart`, { headers: user, tags: { name: 'cart' } });
  const total = cart.status === 200 ? cart.json().total : undefined;
  const order = http.post(`${BASE}/checkout`, JSON.stringify({ orderId: id('order'), expectedTotal: total }),
    { headers: { ...json, ...user }, tags: { name: 'checkout' }, responseCallback: expected });
  check(order, { 'checkout 201 or 409': (r) => r.status === 201 || r.status === 409 });
}
