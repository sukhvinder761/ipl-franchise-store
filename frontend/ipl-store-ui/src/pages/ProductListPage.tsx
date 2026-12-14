import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { Link } from 'react-router';
import { ApiError } from '../api/client';
import type { Product, ProductSearch } from '../api/types';
import { ErrorAlert, Loading, Notice } from '../components/Feedback';
import { formatInr } from '../lib/format';
import { useStore } from '../state/StoreContext';

export const PAGE_SIZES = [2, 12, 24, 50];
export const FRANCHISES = [
  'Mumbai Indians', 'Chennai Super Kings', 'Royal Challengers Bengaluru', 'Kolkata Knight Riders', 'Delhi Capitals',
  'Punjab Kings', 'Rajasthan Royals', 'Sunrisers Hyderabad', 'Gujarat Titans', 'Lucknow Super Giants',
];
export const TYPES: { value: string; label: string }[] = [
  { value: 'jersey', label: 'Jersey' },
  { value: 'cap', label: 'Cap' },
  { value: 'flag', label: 'Flag' },
  { value: 'signed photograph', label: 'Signed photograph' },
  { value: 'other', label: 'Other' },
];

export function stockLabel(p: Pick<Product, 'stockQuantity' | 'stockStatus'>): string {
  // stockStatus is a v1.1 field: fall back to the quantity when an older API omits it.
  const status = p.stockStatus ?? (p.stockQuantity <= 0 ? 'OutOfStock' : 'InStock');
  if (status === 'OutOfStock') return 'Out of stock';
  if (status === 'LowStock') return `Only ${p.stockQuantity} left`;
  return 'In stock';
}

export function ProductListPage() {
  const { api, cart, setQuantity, isLineBusy } = useStore();
  const [form, setForm] = useState<ProductSearch>({ search: '', type: '', franchise: '', inStock: false, pageSize: 12 });
  const [query, setQuery] = useState<ProductSearch>(form);
  const [items, setItems] = useState<Product[]>([]);
  const [next, setNext] = useState<string | null>(null);
  const [total, setTotal] = useState<number | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<ApiError | null>(null);
  const [lastToken, setLastToken] = useState<string | null>(null);
  const [notice, setNotice] = useState('');
  const [addError, setAddError] = useState<ApiError | null>(null);

  const load = useCallback(async (q: ProductSearch, token: string | null) => {
    setLoading(true);
    setError(null);
    setLastToken(token);
    try {
      const page = await api.listProducts({ ...q, continuationToken: token });
      setItems((old) => (token ? [...old, ...page.items] : page.items));
      setNext(page.continuationToken);
      if (!token) setTotal(page.totalCount);
    } catch (e) {
      setError(e as ApiError);
    } finally {
      setLoading(false);
    }
  }, [api]);

  useEffect(() => { void load(query, null); }, [load, query]);

  const submit = (e: FormEvent) => {
    e.preventDefault();
    setQuery({ ...form });
  };

  const add = async (p: Product) => {
    const current = cart?.lines.find((l) => l.productId === p.id)?.quantity ?? 0;
    setNotice('');
    const err = await setQuantity(p.id, Math.min(10, current + 1));
    setAddError(err);
    if (!err) setNotice(`${p.name} added to your cart.`);
  };

  return (
    <section className="section" aria-labelledby="shop-heading">
      <div className="section-heading">
        <h1 id="shop-heading">Shop the collection</h1>
        {total !== null && <span className="muted">Showing {items.length} of {total} products</span>}
      </div>

      <form className="filters" onSubmit={submit} role="search" aria-label="Product search">
        <label className="field">
          <span>Search by name</span>
          <input type="search" value={form.search} onChange={(e) => setForm({ ...form, search: e.target.value })} maxLength={100} />
        </label>
        <label className="field">
          <span>Type</span>
          <select value={form.type} onChange={(e) => setForm({ ...form, type: e.target.value })}>
            <option value="">All types</option>
            {TYPES.map((t) => <option key={t.value} value={t.value}>{t.label}</option>)}
          </select>
        </label>
        <label className="field">
          <span>Franchise</span>
          <select value={form.franchise} onChange={(e) => setForm({ ...form, franchise: e.target.value })}>
            <option value="">All franchises</option>
            {FRANCHISES.map((f) => <option key={f} value={f}>{f}</option>)}
          </select>
        </label>
        <label className="field">
          <span>Per page</span>
          <select value={form.pageSize} onChange={(e) => setForm({ ...form, pageSize: Number(e.target.value) })}>
            {PAGE_SIZES.map((n) => <option key={n} value={n}>{n}</option>)}
          </select>
        </label>
        <label className="check">
          <input type="checkbox" checked={form.inStock} onChange={(e) => setForm({ ...form, inStock: e.target.checked })} />
          In stock only
        </label>
        <button type="submit" className="primary">Search</button>
      </form>

      {notice && <Notice>{notice}</Notice>}
      {addError && <ErrorAlert error={addError} />}
      {error && <ErrorAlert error={error} onRetry={() => void load(query, lastToken)} />}

      {!loading && !error && items.length === 0 && <p className="empty">No products match these filters.</p>}
      <ul className="product-grid" aria-label="Products">
        {items.map((p) => (
          <li className="product-card" key={p.id}>
            <div className="product-info">
              <p className="franchise">{p.franchise}</p>
              <h2 className="product-name"><Link to={`/products/${encodeURIComponent(p.id)}`}>{p.name}</Link></h2>
              {p.isLimitedEdition && <span className="limited-label">Limited edition</span>}
              <div className="product-bottom">
                <strong>{formatInr(p.price)}</strong>
                <span className={p.stockQuantity > 0 ? 'in-stock' : 'out-stock'}>{stockLabel(p)}</span>
              </div>
              <button type="button" className="add-button" disabled={p.stockQuantity === 0 || isLineBusy(p.id)} onClick={() => void add(p)}>
                {isLineBusy(p.id) ? 'Adding…' : `Add ${p.name} to cart`}
              </button>
            </div>
          </li>
        ))}
      </ul>

      {loading && <Loading label="Loading products…" />}
      {next && !loading && (
        <div className="center">
          <button type="button" className="outline" onClick={() => void load(query, next)}>Next page</button>
        </div>
      )}
    </section>
  );
}
