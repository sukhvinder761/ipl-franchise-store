import { describe, expect, it, vi } from 'vitest';
import { ApiError, createApiClient } from './client';

const json = (status: number, body: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json', ...headers } });

function setup(response: Response | Error) {
  const fetchImpl = vi.fn(async () => { if (response instanceof Error) throw response; return response; });
  const api = createApiClient({ baseUrl: 'http://api/api/v1', getAuthHeaders: () => ({ 'X-Demo-User': 'asha' }), fetchImpl: fetchImpl as unknown as typeof fetch });
  const call = () => {
    const [url, init] = fetchImpl.mock.calls[0] as unknown as [string, RequestInit];
    return { url, init, headers: init.headers as Record<string, string> };
  };
  return { api, call };
}

describe('API client contract', () => {
  it('sends cart changes as PUT with the Idempotency-Key and the shopper identity', async () => {
    const { api, call } = setup(json(200, { lines: [] }));
    await api.setCartItem('csk-cap', 3, 'key-0001-abcd');
    const { url, init, headers } = call();
    expect(url).toBe('http://api/api/v1/cart/items/csk-cap');
    expect(init.method).toBe('PUT');
    expect(JSON.parse(init.body as string)).toEqual({ quantity: 3 });
    expect(headers['Idempotency-Key']).toBe('key-0001-abcd');
    expect(headers['X-Demo-User']).toBe('asha');
    expect(headers['X-Correlation-ID']).toMatch(/^[0-9a-f-]{36}$/);
  });

  it('removes a line with DELETE and an Idempotency-Key', async () => {
    const { api, call } = setup(json(200, { lines: [] }));
    await api.removeCartItem('kkr signed/photo', 'key-0002-abcd');
    expect(call().url).toBe('http://api/api/v1/cart/items/kkr%20signed%2Fphoto');
    expect(call().init.method).toBe('DELETE');
  });

  it('sends the client-generated order id and the accepted total on checkout', async () => {
    const { api, call } = setup(json(201, { orderId: 'o-1' }));
    await api.checkout('order-0001-abcd', 10494);
    expect(JSON.parse(call().init.body as string)).toEqual({ orderId: 'order-0001-abcd', expectedTotal: 10494 });
  });

  it('builds the product query and omits empty filters', async () => {
    const { api, call } = setup(json(200, { items: [], continuationToken: null }));
    await api.listProducts({ search: '', type: 'cap', franchise: 'Chennai Super Kings', inStock: false, pageSize: 2, continuationToken: 'tok+1' });
    expect(call().url).toBe('http://api/api/v1/products?type=cap&franchise=Chennai+Super+Kings&pageSize=2&continuationToken=tok%2B1');
  });

  it('turns problem details into a typed ApiError with code and Retry-After', async () => {
    const { api } = setup(json(429, { status: 429, code: 'RATE_LIMITED', detail: 'Slow down' }, { 'Retry-After': '7' }));
    const error = await api.checkout('order-0001-abcd').catch((e) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error.status).toBe(429);
    expect(error.code).toBe('RATE_LIMITED');
    expect(error.retryAfterSeconds).toBe(7);
    expect(error.retryable).toBe(true);
  });

  it('classifies conflicts as not retryable and network failures as retryable', async () => {
    const conflict = await setup(json(409, { status: 409, code: 'CHECKOUT_REJECTED', lines: [] })).api.checkout('order-0001-abcd').catch((e) => e);
    expect(conflict.retryable).toBe(false);
    expect(conflict.problem.lines).toEqual([]);

    const offline = await setup(new TypeError('Failed to fetch')).api.getCart().catch((e) => e);
    expect(offline.status).toBe(0);
    expect(offline.retryable).toBe(true);
  });
});
