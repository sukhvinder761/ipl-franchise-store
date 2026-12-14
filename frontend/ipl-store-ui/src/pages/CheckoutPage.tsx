import { useEffect, useState } from 'react';
import { Link } from 'react-router';
import { ApiError } from '../api/client';
import type { Order } from '../api/types';
import { ErrorAlert, issueText, Loading } from '../components/Feedback';
import { formatDateTime, formatInr } from '../lib/format';
import { useIdempotentAction } from '../lib/useIdempotentAction';
import { useStore } from '../state/StoreContext';
import { CartTotals } from './CartPage';

/**
 * The order id is generated in the browser once per checkout intent and reused for every retry of it, so a
 * double-click, a timeout or a lost response can never create a second order. The shopper always pays the total
 * shown here: it is sent as expectedTotal and the server refuses the order if the real total differs.
 */
export function CheckoutPage() {
  const { api, cart, refreshCart } = useStore();
  const checkout = useIdempotentAction();
  const [accepted, setAccepted] = useState(false);
  const [error, setError] = useState<ApiError | null>(null);
  const [order, setOrder] = useState<Order | null>(null);

  useEffect(() => { void refreshCart(); }, [refreshCart]); // always validate against fresh prices and stock

  // A new total invalidates an earlier acceptance.
  useEffect(() => setAccepted(false), [cart?.total]);

  if (order) {
    return (
      <section className="section narrow" aria-labelledby="done-heading">
        <h1 id="done-heading">Order confirmed</h1>
        <p role="status">Thank you! Order <strong>{order.orderId}</strong> for {formatInr(order.total)} was placed on {formatDateTime(order.createdAtUtc)}.</p>
        <Link to="/orders">View your orders</Link>
      </section>
    );
  }
  if (!cart) return <section className="section narrow"><Loading label="Loading your cart…" /></section>;
  if (cart.lines.length === 0) return <section className="section narrow"><h1>Checkout</h1><p>Your cart is empty. <Link to="/">Continue shopping</Link></p></section>;

  const busy = checkout.isPending('checkout');
  const needsAcceptance = cart.requiresPriceAcceptance;
  const canPlace = cart.canCheckout && (!needsAcceptance || accepted) && !busy;

  const place = async () => {
    setError(null);
    try {
      const placed = await checkout.run('checkout', (orderId) => api.checkout(orderId, cart.total));
      setOrder(placed);
      void refreshCart();
    } catch (e) {
      const err = e as ApiError;
      setError(err);
      if (err.status === 409) void refreshCart(); // show fresh stock/prices next to the rejection
    }
  };

  return (
    <section className="section narrow" aria-labelledby="checkout-heading">
      <h1 id="checkout-heading">Checkout</h1>
      <ul className="orders-list" aria-label="Order summary">
        {cart.lines.map((l) => (
          <li key={l.productId} className="order-line">
            <span>{l.name} × {l.quantity}</span>
            <strong>{formatInr(l.lineTotal)}</strong>
            {l.priceChanged && <b className="price-warning">Was {formatInr(l.addedPrice)}, now {formatInr(l.currentPrice)}</b>}
            {l.issue && <b className="price-warning">{issueText(l.issue, l.availableStock)}</b>}
          </li>
        ))}
      </ul>
      <CartTotals {...cart} />

      {error && (
        <ErrorAlert error={error} onRetry={error.retryable ? () => void place() : undefined}>
          {error.problem.lines && error.problem.lines.length > 0 && (
            <ul aria-label="Items that could not be ordered">
              {error.problem.lines.map((l) => <li key={l.productId}>{l.name}: {issueText(l.reason, l.available)}</li>)}
            </ul>
          )}
          {error.status === 409 && <p>Your cart has been kept. <Link to="/cart">Review your cart</Link></p>}
        </ErrorAlert>
      )}

      {needsAcceptance && (
        <label className="accept">
          <input type="checkbox" checked={accepted} onChange={(e) => setAccepted(e.target.checked)} />
          Prices have changed. I accept the new total of {formatInr(cart.total)}.
        </label>
      )}
      {!cart.canCheckout && <p className="price-warning">Some items cannot be fulfilled. <Link to="/cart">Update your cart</Link></p>}
      <button type="button" className="primary full" disabled={!canPlace} aria-disabled={!canPlace} onClick={() => void place()}>
        {busy ? 'Placing order…' : `Place order for ${formatInr(cart.total)}`}
      </button>
    </section>
  );
}
