import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { ApiError } from '../api/client';
import type { Order } from '../api/types';
import { ErrorAlert, Loading } from '../components/Feedback';
import { formatDateTime, formatInr, istDayToUtc } from '../lib/format';
import { useStore } from '../state/StoreContext';

interface Range { from: string; to: string }

export function OrdersPage() {
  const { api, user } = useStore();
  const [form, setForm] = useState<Range>({ from: '', to: '' });
  const [range, setRange] = useState<Range>(form);
  const [orders, setOrders] = useState<Order[]>([]);
  const [next, setNext] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<ApiError | null>(null);
  const [rangeError, setRangeError] = useState('');

  const load = useCallback(async (r: Range, token: string | null) => {
    setLoading(true);
    setError(null);
    try {
      // Dates are picked in IST and converted to the UTC instants the API stores and filters on.
      const page = await api.listOrders({
        fromUtc: r.from ? istDayToUtc(r.from, 'start') : undefined,
        toUtc: r.to ? istDayToUtc(r.to, 'end') : undefined,
        continuationToken: token,
        pageSize: 10,
      });
      setOrders((old) => (token ? [...old, ...page.items] : page.items));
      setNext(page.continuationToken);
    } catch (e) {
      setError(e as ApiError);
    } finally {
      setLoading(false);
    }
  }, [api]);

  useEffect(() => { void load(range, null); }, [load, range, user]);

  const apply = (e: FormEvent) => {
    e.preventDefault();
    if (form.from && form.to && form.from > form.to) {
      setRangeError('The "From" date must be on or before the "To" date.');
      return;
    }
    setRangeError('');
    setRange({ ...form });
  };

  return (
    <section className="section narrow" aria-labelledby="orders-heading">
      <h1 id="orders-heading">My orders</h1>
      <form className="filters date-filters" onSubmit={apply} aria-label="Filter orders by date">
        <label>From (IST) <input type="date" value={form.from} onChange={(e) => setForm({ ...form, from: e.target.value })} aria-invalid={!!rangeError} aria-describedby="range-error" /></label>
        <label>To (IST) <input type="date" value={form.to} onChange={(e) => setForm({ ...form, to: e.target.value })} aria-invalid={!!rangeError} aria-describedby="range-error" /></label>
        <button type="submit" className="outline">Apply dates</button>
      </form>
      <p id="range-error" role="alert" className="price-warning">{rangeError}</p>

      {error && <ErrorAlert error={error} onRetry={() => void load(range, null)} />}
      {!loading && !error && orders.length === 0 && <p className="empty">No orders in this period.</p>}
      <ul className="orders-list" aria-label="Orders, newest first">
        {orders.map((o) => (
          <li className="order-card" key={o.orderId}>
            <div className="order-head">
              <div><small>Order</small><strong>{o.orderId}</strong></div>
              <span className="order-status">{o.status}</span>
            </div>
            <p className="muted"><time dateTime={o.createdAtUtc}>{formatDateTime(o.createdAtUtc)}</time></p>
            <ul>
              {o.lines.map((l) => (
                <li className="order-line" key={l.productId}>
                  <span>{l.productName} × {l.quantity} @ {formatInr(l.unitPrice)}</span>
                  <strong>{formatInr(l.lineTotal)}</strong>
                </li>
              ))}
            </ul>
            <div className="order-total"><span>Total</span><strong>{formatInr(o.total)}</strong></div>
          </li>
        ))}
      </ul>
      {loading && <Loading label="Loading orders…" />}
      {next && !loading && <div className="center"><button type="button" className="outline" onClick={() => void load(range, next)}>More orders</button></div>}
    </section>
  );
}
