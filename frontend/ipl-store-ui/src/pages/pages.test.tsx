import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { cart, deferred, fakeApi, line, networkError, order, page, problem, product, renderAt } from '../test/fixtures';

beforeEach(() => localStorage.clear());

async function expectNoAxeViolations(container: HTMLElement) {
  // color-contrast needs real layout, which jsdom does not have.
  const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
  expect(results.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(', ')}`)).toEqual([]);
}

describe('Product list', () => {
  it('shows a loading state, then products with rupee prices and stock status', async () => {
    const d = deferred<ReturnType<typeof page>>();
    const api = fakeApi({ listProducts: vi.fn(() => d.promise) as never });
    renderAt('/', api);
    expect(screen.getByRole('status')).toHaveTextContent(/loading products/i);
    d.resolve(page([product(), product({ id: 'kkr', name: 'KKR Signed Photo', price: 4999, stockQuantity: 0, stockStatus: 'OutOfStock' })], 'next', 4));

    expect(await screen.findByText('₹499.00')).toBeInTheDocument();
    expect(screen.getByText('₹4,999.00')).toBeInTheDocument();
    expect(screen.getByText('Out of stock')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /add kkr signed photo to cart/i })).toBeDisabled();
    expect(screen.getByText(/showing 2 of 4/i)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /next page/i })).toBeInTheDocument();
  });

  it('shows a failure with a retry that recovers', async () => {
    const listProducts = vi.fn().mockRejectedValueOnce(networkError()).mockResolvedValue(page([product()]));
    renderAt('/', fakeApi({ listProducts }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/could not reach the store/i);
    await userEvent.click(within(alert).getByRole('button', { name: 'Retry' }));
    expect(await screen.findByText('CSK Cap')).toBeInTheDocument();
  });

  it('sends combined filters when searching', async () => {
    const api = fakeApi();
    renderAt('/', api);
    await screen.findByText('CSK Cap');
    await userEvent.selectOptions(screen.getByLabelText('Type'), 'cap');
    await userEvent.selectOptions(screen.getByLabelText('Franchise'), 'Chennai Super Kings');
    await userEvent.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(api.listProducts).toHaveBeenLastCalledWith(expect.objectContaining({ type: 'cap', franchise: 'Chennai Super Kings', continuationToken: null })));
  });

  it('a double-click on "Add to cart" sends one request', async () => {
    const d = deferred<ReturnType<typeof cart>>();
    const api = fakeApi({ setCartItem: vi.fn(() => d.promise) as never });
    renderAt('/', api);
    const button = await screen.findByRole('button', { name: /add csk cap to cart/i });
    await userEvent.dblClick(button);
    d.resolve(cart([line({ quantity: 1, lineTotal: 499 })]));
    expect(await screen.findByText(/added to your cart/i)).toBeInTheDocument();
    expect(api.setCartItem).toHaveBeenCalledTimes(1);
  });

  it('announces a rejected add (out of stock)', async () => {
    const api = fakeApi({ setCartItem: vi.fn().mockRejectedValue(problem(409, 'INSUFFICIENT_STOCK', { available: 1 })) });
    renderAt('/', api);
    await userEvent.click(await screen.findByRole('button', { name: /add csk cap to cart/i }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Only 1 left in stock.');
  });

  it('has no detectable accessibility violations', async () => {
    const { container } = renderAt('/', fakeApi());
    await screen.findByText('CSK Cap');
    await expectNoAxeViolations(container);
  });
});

describe('Cart', () => {
  it('flags price changes and stock problems and blocks checkout until resolved', async () => {
    const api = fakeApi({
      getCart: vi.fn().mockResolvedValue(cart([
        line({ priceChanged: true, currentPrice: 549, lineTotal: 1647 }),
        line({ productId: 'kkr', name: 'KKR Signed Photo', quantity: 2, availableStock: 1, issue: 'INSUFFICIENT_STOCK', currentPrice: 4999, addedPrice: 4999, lineTotal: 9998 }),
      ])),
    });
    renderAt('/cart', api);
    expect(await screen.findByText('Price changed from ₹499.00 to ₹549.00.')).toBeInTheDocument();
    expect(screen.getByText(/only 1 available/i)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /proceed to checkout/i })).not.toBeInTheDocument();
  });

  it('changes quantity with a labelled control and has no accessibility violations', async () => {
    const api = fakeApi({ getCart: vi.fn().mockResolvedValue(cart([line()])) });
    const { container } = renderAt('/cart', api);
    await userEvent.selectOptions(await screen.findByLabelText('Quantity for CSK Cap'), '5');
    expect(api.setCartItem).toHaveBeenCalledWith('csk-cap', 5, expect.any(String));
    await expectNoAxeViolations(container);
  });
});

describe('Checkout', () => {
  const ready = () => fakeApi({ getCart: vi.fn().mockResolvedValue(cart([line()])) });

  it('double-click places one order with the shown total', async () => {
    const d = deferred<ReturnType<typeof order>>();
    const api = { ...ready(), checkout: vi.fn(() => d.promise) };
    renderAt('/checkout', api as never);
    const button = await screen.findByRole('button', { name: /place order for ₹1,497.00/i });
    await userEvent.dblClick(button);
    expect(screen.getByRole('button', { name: /placing order/i })).toBeDisabled();
    d.resolve(order());
    expect(await screen.findByRole('heading', { name: /order confirmed/i })).toBeInTheDocument();
    expect(api.checkout).toHaveBeenCalledTimes(1);
    expect(api.checkout).toHaveBeenCalledWith(expect.any(String), 1497);
  });

  it('retry after a network failure reuses the same order id', async () => {
    const checkout = vi.fn().mockRejectedValueOnce(networkError()).mockResolvedValue(order());
    renderAt('/checkout', { ...ready(), checkout });
    await userEvent.click(await screen.findByRole('button', { name: /place order/i }));
    await userEvent.click(within(await screen.findByRole('alert')).getByRole('button', { name: 'Retry' }));
    await screen.findByRole('heading', { name: /order confirmed/i });
    expect(checkout).toHaveBeenCalledTimes(2);
    expect(checkout.mock.calls[1][0]).toBe(checkout.mock.calls[0][0]);
  });

  it('a rejected order lists the failing lines and says the cart was kept', async () => {
    const rejection = problem(409, 'CHECKOUT_REJECTED', {
      detail: 'Some items cannot be fulfilled. No order was created and your cart is unchanged.',
      lines: [{ productId: 'kkr', name: 'KKR Signed Photo', reason: 'OUT_OF_STOCK', requested: 1, available: 0, addedPrice: 4999, currentPrice: 4999 }],
    });
    renderAt('/checkout', { ...ready(), checkout: vi.fn().mockRejectedValue(rejection) });
    await userEvent.click(await screen.findByRole('button', { name: /place order/i }));
    const alert = await screen.findByRole('alert');
    expect(within(alert).getByRole('list', { name: /could not be ordered/i })).toHaveTextContent('KKR Signed Photo: Out of stock');
    expect(alert).toHaveTextContent(/your cart has been kept/i);
    expect(within(alert).queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument();
  });

  it('requires explicit acceptance of a changed total (stale data)', async () => {
    const api = fakeApi({ getCart: vi.fn().mockResolvedValue(cart([line({ priceChanged: true, currentPrice: 549, lineTotal: 1647 })])) });
    renderAt('/checkout', api);
    const button = await screen.findByRole('button', { name: /place order for ₹1,647.00/i });
    expect(button).toBeDisabled();
    await userEvent.click(screen.getByLabelText(/i accept the new total of ₹1,647.00/i));
    await userEvent.click(button);
    expect(api.checkout).toHaveBeenCalledWith(expect.any(String), 1647);
  });

  it('has no detectable accessibility violations', async () => {
    const { container } = renderAt('/checkout', ready());
    await screen.findByRole('button', { name: /place order/i });
    await expectNoAxeViolations(container);
  });
});

describe('Order history', () => {
  it('shows orders in IST with purchase-time prices', async () => {
    renderAt('/orders', fakeApi());
    expect(await screen.findByText(/12:00\s?pm IST/i)).toBeInTheDocument();
    expect(screen.getByText('CSK Cap × 3 @ ₹499.00')).toBeInTheDocument();
  });

  it('validates the date range and announces the error', async () => {
    const api = fakeApi();
    renderAt('/orders', api);
    await screen.findByText(/order-asha-0001/);
    await userEvent.type(screen.getByLabelText('From (IST)'), '2026-04-10');
    await userEvent.type(screen.getByLabelText('To (IST)'), '2026-04-01');
    await userEvent.click(screen.getByRole('button', { name: /apply dates/i }));
    expect(screen.getByText(/must be on or before/i)).toHaveAttribute('role', 'alert');
    expect(api.listOrders).toHaveBeenCalledTimes(1);
  });

  it('sends the IST day range as UTC instants', async () => {
    const api = fakeApi();
    renderAt('/orders', api);
    await screen.findByText(/order-asha-0001/);
    await userEvent.type(screen.getByLabelText('From (IST)'), '2026-04-01');
    await userEvent.click(screen.getByRole('button', { name: /apply dates/i }));
    await waitFor(() => expect(api.listOrders).toHaveBeenLastCalledWith(expect.objectContaining({ fromUtc: '2026-03-31T18:30:00.000Z' })));
  });
});
