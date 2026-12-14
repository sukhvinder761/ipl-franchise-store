import { render } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import { ApiError, type ApiClient } from '../api/client';
import type { Cart, CartLine, Order, Page, Product } from '../api/types';
import { AppRoutes } from '../App';
import { StoreProvider } from '../state/StoreContext';

export const product = (p: Partial<Product> = {}): Product => ({
  id: 'csk-cap', name: 'CSK Cap', type: 'cap', franchise: 'Chennai Super Kings', description: 'Official cap.',
  price: 499, stockQuantity: 100, isLimitedEdition: false, version: '"v1"', stockStatus: 'InStock', ...p,
});

export const line = (l: Partial<CartLine> = {}): CartLine => ({
  productId: 'csk-cap', name: 'CSK Cap', franchise: 'Chennai Super Kings', quantity: 3, addedPrice: 499, currentPrice: 499,
  lineTotal: 1497, priceChanged: false, availableStock: 100, issue: null, ...l,
});

export const cart = (lines: CartLine[] = [], extra: Partial<Cart> = {}): Cart => {
  const subtotal = lines.reduce((s, l) => s + l.lineTotal, 0);
  return { lines, subtotal, shipping: 0, total: subtotal, requiresPriceAcceptance: lines.some((l) => l.priceChanged), canCheckout: lines.length > 0 && lines.every((l) => !l.issue), ...extra };
};

export const page = <T,>(items: T[], continuationToken: string | null = null, totalCount: number | null = items.length): Page<T> =>
  ({ items, continuationToken, pageSize: 12, totalCount });

export const order = (o: Partial<Order> = {}): Order => ({
  orderId: 'order-asha-0001', createdAtUtc: '2026-04-01T06:30:00Z', status: 'Confirmed',
  lines: [{ productId: 'csk-cap', productName: 'CSK Cap', franchise: 'Chennai Super Kings', unitPrice: 499, quantity: 3, lineTotal: 1497 }],
  subtotal: 1497, shipping: 0, total: 1497, ...o,
});

export const problem = (status: number, code: string, extra: Record<string, unknown> = {}, retryAfter?: number) =>
  new ApiError(status, { status, code, detail: `${code} detail`, ...extra }, retryAfter);

export const networkError = () => new ApiError(0, { title: 'Network error' });

/** Promise whose resolution the test controls, to hold a request "in flight". */
export function deferred<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

export function fakeApi(overrides: Partial<ApiClient> = {}): ApiClient {
  return {
    listProducts: vi.fn().mockResolvedValue(page([product()])),
    getProduct: vi.fn().mockResolvedValue(product()),
    getCart: vi.fn().mockResolvedValue(cart()),
    setCartItem: vi.fn().mockResolvedValue(cart([line()])),
    removeCartItem: vi.fn().mockResolvedValue(cart()),
    checkout: vi.fn().mockResolvedValue(order()),
    listOrders: vi.fn().mockResolvedValue(page([order()])),
    getOrder: vi.fn().mockResolvedValue(order()),
    ...overrides,
  };
}

export function renderAt(path: string, api: ApiClient) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <StoreProvider api={api}>
        <AppRoutes />
      </StoreProvider>
    </MemoryRouter>,
  );
}
