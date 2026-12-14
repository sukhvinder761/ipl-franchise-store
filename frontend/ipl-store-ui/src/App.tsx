import { BrowserRouter, NavLink, Route, Routes } from 'react-router';
import type { ApiClient } from './api/client';
import { CartPage } from './pages/CartPage';
import { CheckoutPage } from './pages/CheckoutPage';
import { OrdersPage } from './pages/OrdersPage';
import { ProductDetailPage } from './pages/ProductDetailPage';
import { ProductListPage } from './pages/ProductListPage';
import { DEMO_USERS, StoreProvider, useStore } from './state/StoreContext';

function Header() {
  const { user, setUser, cart } = useStore();
  const count = cart?.lines.reduce((n, l) => n + l.quantity, 0) ?? 0;
  return (
    <header className="topbar">
      <a className="skip-link" href="#main">Skip to content</a>
      <NavLink className="brand" to="/">IPL Official Store</NavLink>
      <nav aria-label="Main">
        <NavLink to="/" end>Shop</NavLink>
        <NavLink to="/cart">Cart <span aria-label={`${count} items`}>({count})</span></NavLink>
        <NavLink to="/orders">My orders</NavLink>
      </nav>
      <label className="user-switch">
        <span>Shopper (demo)</span>
        <select value={user} onChange={(e) => setUser(e.target.value)}>
          {DEMO_USERS.map((u) => <option key={u} value={u}>{u[0].toUpperCase() + u.slice(1)}</option>)}
        </select>
      </label>
    </header>
  );
}

export function AppRoutes() {
  return (
    <div className="app-shell">
      <Header />
      <main id="main">
        <Routes>
          <Route path="/" element={<ProductListPage />} />
          <Route path="/products/:id" element={<ProductDetailPage />} />
          <Route path="/cart" element={<CartPage />} />
          <Route path="/checkout" element={<CheckoutPage />} />
          <Route path="/orders" element={<OrdersPage />} />
          <Route path="*" element={<section className="section narrow"><h1>Page not found</h1></section>} />
        </Routes>
      </main>
      <footer><span>IPL Official Store</span><span>Prices in INR, inclusive of taxes</span></footer>
    </div>
  );
}

export default function App({ api }: { api?: ApiClient }) {
  return (
    <BrowserRouter>
      <StoreProvider api={api}>
        <AppRoutes />
      </StoreProvider>
    </BrowserRouter>
  );
}
