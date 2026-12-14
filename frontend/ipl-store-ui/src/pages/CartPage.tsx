import { useState } from 'react';
import { Link } from 'react-router';
import { ApiError } from '../api/client';
import type { CartLine } from '../api/types';
import { ErrorAlert, issueText, Loading } from '../components/Feedback';
import { formatInr } from '../lib/format';
import { useStore } from '../state/StoreContext';

export function CartTotals({ subtotal, shipping, total }: { subtotal: number; shipping: number; total: number }) {
  return (
    <dl className="totals">
      <div><dt>Subtotal</dt><dd>{formatInr(subtotal)}</dd></div>
      <div><dt>Shipping</dt><dd>{shipping === 0 ? 'Free' : formatInr(shipping)}</dd></div>
      <div className="grand"><dt>Total (incl. taxes)</dt><dd>{formatInr(total)}</dd></div>
    </dl>
  );
}

function LineRow({ line, onError }: { line: CartLine; onError: (e: ApiError | null) => void }) {
  const { setQuantity, removeLine, isLineBusy } = useStore();
  const busy = isLineBusy(line.productId);
  const max = Math.max(line.quantity, Math.min(10, line.availableStock));
  const warningId = `warn-${line.productId}`;

  return (
    <li className="cart-line" aria-busy={busy}>
      <div className="cart-desc">
        <strong>{line.name}</strong>
        <small>{line.franchise}</small>
        <span>{formatInr(line.currentPrice)} each</span>
        <div id={warningId}>
          {line.priceChanged && (
            <b className="price-warning">
              Price changed from {formatInr(line.addedPrice)} to {formatInr(line.currentPrice)}.
            </b>
          )}
          {line.issue && <b className="price-warning">{issueText(line.issue, line.availableStock)}</b>}
        </div>
      </div>
      <label className="field">
        <span>Quantity for {line.name}</span>
        <select
          value={line.quantity}
          disabled={busy}
          aria-describedby={warningId}
          onChange={async (e) => onError(await setQuantity(line.productId, Number(e.target.value)))}
        >
          {Array.from({ length: max }, (_, i) => i + 1).map((n) => <option key={n} value={n}>{n}</option>)}
        </select>
      </label>
      <strong>{formatInr(line.lineTotal)}</strong>
      <button type="button" className="outline" disabled={busy} onClick={async () => onError(await removeLine(line.productId))}>
        Remove {line.name}
      </button>
    </li>
  );
}

export function CartPage() {
  const { cart, cartError, refreshCart } = useStore();
  const [error, setError] = useState<ApiError | null>(null);

  if (cartError && !cart) return <section className="section narrow"><ErrorAlert error={cartError} onRetry={() => void refreshCart()} /></section>;
  if (!cart) return <section className="section narrow"><Loading label="Loading your cart…" /></section>;

  return (
    <section className="section narrow" aria-labelledby="cart-heading">
      <h1 id="cart-heading">Your cart</h1>
      {error && <ErrorAlert error={error} />}
      {cart.lines.length === 0 ? (
        <div className="empty"><p>Your cart is empty.</p><Link to="/">Continue shopping</Link></div>
      ) : (
        <>
          <ul className="cart-list" aria-label="Cart items">
            {cart.lines.map((line) => <LineRow key={line.productId} line={line} onError={setError} />)}
          </ul>
          {cart.requiresPriceAcceptance && (
            <p className="price-warning" role="status">Some prices changed since you added them. You will confirm the new total at checkout.</p>
          )}
          <div className="checkout-panel">
            <CartTotals {...cart} />
            {cart.canCheckout
              ? <Link className="primary full" to="/checkout">Proceed to checkout</Link>
              : <p className="price-warning">Resolve the highlighted items before checking out.</p>}
          </div>
        </>
      )}
    </section>
  );
}
