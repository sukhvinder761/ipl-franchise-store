import type { Cart, Order, Page, Problem, Product, ProductSearch } from './types';

/**
 * Error raised for every non-2xx response or network failure. Components branch on `status`/`code`,
 * never on message text. `retryable` means the same request (same idempotency key) may be sent again.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly problem: Problem;
  readonly retryAfterSeconds?: number;

  constructor(status: number, problem: Problem, retryAfterSeconds?: number) {
    super(problem.detail ?? problem.title ?? (status === 0 ? 'Network error. Check your connection and retry.' : `Request failed (${status}).`));
    this.name = 'ApiError';
    this.status = status;
    this.problem = problem;
    this.retryAfterSeconds = retryAfterSeconds;
  }

  get code(): string | undefined { return this.problem.code; }

  /** Network failure, timeout, throttling, contention or a server error: safe to retry with the same key. */
  get retryable(): boolean {
    return this.status === 0 || this.status === 429 || this.status >= 500 || this.code === 'HIGH_CONTENTION';
  }
}

export interface ApiClientOptions {
  baseUrl: string;
  /**
   * Auth seam. Local/demo: returns the X-Demo-User header. Azure: returns { Authorization: 'Bearer <token>' }
   * from MSAL acquireTokenSilent (Entra External ID). Nothing else in the app knows how identity works.
   */
  getAuthHeaders: () => Record<string, string> | Promise<Record<string, string>>;
  fetchImpl?: typeof fetch;
  timeoutMs?: number;
}

export interface ApiClient {
  listProducts(query: ProductSearch): Promise<Page<Product>>;
  getProduct(id: string): Promise<Product>;
  getCart(): Promise<Cart>;
  setCartItem(productId: string, quantity: number, idempotencyKey: string): Promise<Cart>;
  removeCartItem(productId: string, idempotencyKey: string): Promise<Cart>;
  checkout(orderId: string, expectedTotal?: number): Promise<Order>;
  listOrders(query: { fromUtc?: string; toUtc?: string; continuationToken?: string | null; pageSize?: number }): Promise<Page<Order>>;
  getOrder(orderId: string): Promise<Order>;
}

export function createApiClient({ baseUrl, getAuthHeaders, fetchImpl, timeoutMs = 15000 }: ApiClientOptions): ApiClient {
  const doFetch = fetchImpl ?? ((input: RequestInfo | URL, init?: RequestInit) => fetch(input, init));

  async function request<T>(path: string, init: RequestInit & { headers?: Record<string, string> } = {}): Promise<T> {
    const authHeaders = await getAuthHeaders();
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    let response: Response;
    try {
      response = await doFetch(`${baseUrl}${path}`, {
        ...init,
        signal: controller.signal,
        headers: {
          Accept: 'application/json',
          ...(init.body ? { 'Content-Type': 'application/json' } : {}),
          ...authHeaders,
          'X-Correlation-ID': crypto.randomUUID(),
          ...init.headers,
        },
      });
    } catch {
      throw new ApiError(0, { title: 'Network error', detail: 'Could not reach the store. Check your connection and retry.' });
    } finally {
      clearTimeout(timer);
    }

    if (!response.ok) {
      const problem: Problem = await response.json().catch(() => ({ status: response.status }));
      const retryAfter = Number(response.headers.get('Retry-After'));
      throw new ApiError(response.status, problem, Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter : undefined);
    }
    return (await response.json()) as T;
  }

  const query = (params: Record<string, string | number | boolean | null | undefined>) => {
    const qs = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) if (v !== undefined && v !== null && v !== '' && v !== false) qs.set(k, String(v));
    const s = qs.toString();
    return s ? `?${s}` : '';
  };

  return {
    listProducts: (q) => request(`/products${query({ search: q.search, type: q.type, franchise: q.franchise, inStock: q.inStock, pageSize: q.pageSize, continuationToken: q.continuationToken })}`),
    getProduct: (id) => request(`/products/${encodeURIComponent(id)}`),
    getCart: () => request('/cart'),
    setCartItem: (productId, quantity, key) =>
      request(`/cart/items/${encodeURIComponent(productId)}`, { method: 'PUT', body: JSON.stringify({ quantity }), headers: { 'Idempotency-Key': key } }),
    removeCartItem: (productId, key) =>
      request(`/cart/items/${encodeURIComponent(productId)}`, { method: 'DELETE', headers: { 'Idempotency-Key': key } }),
    checkout: (orderId, expectedTotal) =>
      request('/checkout', { method: 'POST', body: JSON.stringify({ orderId, expectedTotal: expectedTotal ?? null }) }),
    listOrders: (q) => request(`/orders${query({ fromUtc: q.fromUtc, toUtc: q.toUtc, continuationToken: q.continuationToken, pageSize: q.pageSize })}`),
    getOrder: (orderId) => request(`/orders/${encodeURIComponent(orderId)}`),
  };
}
