import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { ApiError, createApiClient, type ApiClient } from '../api/client';
import type { Cart } from '../api/types';
import { useIdempotentAction } from '../lib/useIdempotentAction';

export const DEMO_USERS = ['asha', 'ravi'] as const;
const USER_KEY = 'ipl-demo-user';

interface StoreState {
  api: ApiClient;
  user: string;
  setUser(user: string): void;
  cart: Cart | null;
  cartError: ApiError | null;
  refreshCart(): Promise<void>;
  /** Sets a line's quantity (adds the line if absent). Resolves to an error instead of throwing, for easy UI handling. */
  setQuantity(productId: string, quantity: number): Promise<ApiError | null>;
  removeLine(productId: string): Promise<ApiError | null>;
  isLineBusy(productId: string): boolean;
}

const StoreContext = createContext<StoreState | null>(null);

export function useStore(): StoreState {
  const ctx = useContext(StoreContext);
  if (!ctx) throw new Error('useStore must be used inside <StoreProvider>');
  return ctx;
}

const toApiError = (e: unknown) => (e instanceof ApiError ? e : new ApiError(0, { detail: 'Unexpected error.' }));

export function StoreProvider({ children, api: injected }: { children: ReactNode; api?: ApiClient }) {
  const [user, setUserState] = useState(() => localStorage.getItem(USER_KEY) ?? DEMO_USERS[0]);
  const api = useMemo(
    () => injected ?? createApiClient({ baseUrl: import.meta.env.VITE_API_BASE_URL ?? '/api/v1', getAuthHeaders: () => ({ 'X-Demo-User': localStorage.getItem(USER_KEY) ?? DEMO_USERS[0] }) }),
    [injected],
  );
  const [cart, setCart] = useState<Cart | null>(null);
  const [cartError, setCartError] = useState<ApiError | null>(null);
  const actions = useIdempotentAction();

  const refreshCart = useCallback(async () => {
    try {
      setCart(await api.getCart());
      setCartError(null);
    } catch (e) {
      setCartError(toApiError(e));
    }
  }, [api]);

  useEffect(() => { void refreshCart(); }, [refreshCart, user]);

  const setUser = useCallback((next: string) => {
    localStorage.setItem(USER_KEY, next);
    setCart(null);
    setUserState(next);
  }, []);

  const mutate = useCallback(async (intent: string, call: (key: string) => Promise<Cart>) => {
    try {
      setCart(await actions.run(intent, call));
      return null;
    } catch (e) {
      const error = toApiError(e);
      // Stale data is the usual cause of a 409 (stock or price moved): reload so the page shows the truth.
      if (error.status === 409) void refreshCart();
      return error;
    }
  }, [actions, refreshCart]);

  const value: StoreState = {
    api,
    user,
    setUser,
    cart,
    cartError,
    refreshCart,
    setQuantity: (productId, quantity) => mutate(`line:${productId}:set:${quantity}`, (key) => api.setCartItem(productId, quantity, key)),
    removeLine: (productId) => mutate(`line:${productId}:remove`, (key) => api.removeCartItem(productId, key)),
    isLineBusy: (productId) => actions.isPendingPrefix(`line:${productId}:`),
  };
  return <StoreContext.Provider value={value}>{children}</StoreContext.Provider>;
}
