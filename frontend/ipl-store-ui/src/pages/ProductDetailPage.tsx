import { useCallback, useEffect, useState } from 'react';
import { Link, useParams } from 'react-router';
import { ApiError } from '../api/client';
import type { Product } from '../api/types';
import { ErrorAlert, Loading, Notice } from '../components/Feedback';
import { formatInr } from '../lib/format';
import { useStore } from '../state/StoreContext';
import { stockLabel } from './ProductListPage';

export function ProductDetailPage() {
  const { id = '' } = useParams();
  const { api, setQuantity, isLineBusy, cart } = useStore();
  const [product, setProduct] = useState<Product | null>(null);
  const [error, setError] = useState<ApiError | null>(null);
  const [qty, setQty] = useState(1);
  const [notice, setNotice] = useState('');
  const [addError, setAddError] = useState<ApiError | null>(null);

  const load = useCallback(async () => {
    setError(null);
    try { setProduct(await api.getProduct(id)); } catch (e) { setError(e as ApiError); }
  }, [api, id]);
  useEffect(() => { void load(); }, [load]);

  if (error) return <section className="section narrow"><ErrorAlert error={error} onRetry={error.status === 404 ? undefined : () => void load()} /><Link to="/">Back to products</Link></section>;
  if (!product) return <section className="section narrow"><Loading label="Loading product…" /></section>;

  const inCart = cart?.lines.find((l) => l.productId === product.id)?.quantity ?? 0;
  const max = Math.max(0, Math.min(10, product.stockQuantity));

  const add = async () => {
    setNotice('');
    const err = await setQuantity(product.id, qty);
    setAddError(err);
    if (err?.code === 'INSUFFICIENT_STOCK') void load(); // stock moved under us: show the fresh number
    if (!err) setNotice(`Cart updated: ${qty} × ${product.name}.`);
  };

  return (
    <section className="section narrow" aria-labelledby="product-heading">
      <Link to="/">← Back to products</Link>
      <p className="eyebrow">{product.franchise}</p>
      <h1 id="product-heading">{product.name}</h1>
      {product.isLimitedEdition && <span className="limited-label">Limited edition</span>}
      <p>{product.description}</p>
      <p><strong>{formatInr(product.price)}</strong> <span className="muted">(inclusive of taxes)</span> · {stockLabel(product)}</p>
      {inCart > 0 && <p className="muted">You have {inCart} in your cart.</p>}
      {notice && <Notice>{notice}</Notice>}
      {addError && <ErrorAlert error={addError} />}
      {max > 0 && (
        <div className="filters">
          <label className="field">
            <span>Quantity</span>
            <select value={qty} onChange={(e) => setQty(Number(e.target.value))}>
              {Array.from({ length: max }, (_, i) => i + 1).map((n) => <option key={n} value={n}>{n}</option>)}
            </select>
          </label>
          <button type="button" className="primary" disabled={isLineBusy(product.id)} onClick={() => void add()}>
            {isLineBusy(product.id) ? 'Updating cart…' : inCart > 0 ? 'Update cart' : 'Add to cart'}
          </button>
        </div>
      )}
    </section>
  );
}
