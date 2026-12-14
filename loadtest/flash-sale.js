// Flash sale: many shoppers race for a limited edition with very little stock.
// Pass criteria: orders created <= stock, stock ends at exactly 0, and no 5xx responses.
//
//   k6 run -e BASE_URL=http://localhost:5080/api/v1 -e STOCK=2 -e BUYERS=300 loadtest/flash-sale.js
//   docker run --rm -i -v "$PWD/loadtest:/scripts" grafana/k6 run -e BASE_URL=http://host.docker.internal:5080/api/v1 /scripts/flash-sale.js
//
// Needs the API in Development (demo auth headers). Raise rate limits for the run, e.g.
// RateLimits__SearchPermitsPerMinute=100000, because all virtual users share one IP for anonymous calls.
import http from 'k6/http';
import { check, fail } from 'k6';
import { Counter } from 'k6/metrics';

const BASE = __ENV.BASE_URL || 'http://localhost:5080/api/v1';
const PRODUCT = __ENV.PRODUCT || 'kkr-signed-photo';
const STOCK = Number(__ENV.STOCK || 2);
const BUYERS = Number(__ENV.BUYERS || 300);

const ordersCreated = new Counter('orders_created');
const rejectedAtCart = new Counter('rejected_at_cart');
const rejectedAtCheckout = new Counter('rejected_at_checkout');
const unexpected = new Counter('unexpected_responses');

export const options = {
  scenarios: {
    flash_sale: { executor: 'shared-iterations', vus: Math.min(100, BUYERS), iterations: BUYERS, maxDuration: '2m' },
  },
  thresholds: {
    orders_created: [`count<=${STOCK}`], // never oversell
    unexpected_responses: ['count<1'],   // every response is a success or a clean business rejection
    'http_req_duration{name:checkout}': ['p(95)<2000'],
  },
};

const json = { 'Content-Type': 'application/json' };
const id = (prefix) => `${prefix}-${__VU}-${__ITER}-${Date.now().toString(36)}`;

export function setup() {
  const admin = { 'X-Demo-User': 'loadtest-admin', 'X-Demo-Roles': 'catalog.admin' };
  const current = http.get(`${BASE}/products/${PRODUCT}`, { headers: admin });
  if (current.status !== 200) fail(`cannot read ${PRODUCT}: ${current.status}`);
  const body = current.json();
  const res = http.put(`${BASE}/admin/products/${PRODUCT}`,
    JSON.stringify({ price: body.price, stockQuantity: STOCK, reason: 'Load test: flash sale setup' }),
    { headers: { ...json, ...admin, 'If-Match': current.headers.Etag || current.headers.ETag } });
  if (res.status !== 200) fail(`cannot set stock: ${res.status} ${res.body}`);
  return { price: body.price };
}

export default function () {
  const user = { 'X-Demo-User': id('fan').toLowerCase().slice(0, 40) };

  const add = http.put(`${BASE}/cart/items/${PRODUCT}`, JSON.stringify({ quantity: 1 }),
    { headers: { ...json, ...user, 'Idempotency-Key': id('add') }, tags: { name: 'add_to_cart' } });
  if (add.status === 409) { rejectedAtCart.add(1); return; }        // already sold out
  if (add.status !== 200) { unexpected.add(1); return; }

  const order = http.post(`${BASE}/checkout`, JSON.stringify({ orderId: id('order') }),
    { headers: { ...json, ...user }, tags: { name: 'checkout' } });
  if (order.status === 201) ordersCreated.add(1);
  else if (order.status === 409) rejectedAtCheckout.add(1);           // lost the race: out of stock / high demand
  else unexpected.add(1);

  check(order, { 'checkout is 201 or 409': (r) => r.status === 201 || r.status === 409 });
}

export function teardown() {
  const product = http.get(`${BASE}/products/${PRODUCT}`).json();
  console.log(`Final stock of ${PRODUCT}: ${product.stockQuantity} (started at ${STOCK})`);
  if (product.stockQuantity !== 0) fail(`stock should be 0 after the sale, is ${product.stockQuantity}`);
}
