import { useCallback, useRef, useState } from 'react';
import { ApiError } from '../api/client';

export const newId = (): string => crypto.randomUUID();

/**
 * Runs one user intent (e.g. "add CSK Cap x3") at most once on the server:
 *  - while a request is in flight, further calls return the same promise (double-click safe);
 *  - after a retryable failure (network, 5xx, 429) the SAME key is kept, so "Retry" cannot apply it twice;
 *  - after success or a definitive rejection (4xx) the key is dropped and the next intent gets a new one.
 * Keys are per intent name, so different products/actions never share a key.
 */
export function useIdempotentAction() {
  const keys = useRef(new Map<string, string>());
  const inFlight = useRef(new Map<string, Promise<unknown>>());
  const [pending, setPending] = useState<ReadonlySet<string>>(new Set());

  const run = useCallback(<T,>(intent: string, action: (key: string) => Promise<T>): Promise<T> => {
    const existing = inFlight.current.get(intent);
    if (existing) return existing as Promise<T>;

    let key = keys.current.get(intent);
    if (!key) {
      key = newId();
      keys.current.set(intent, key);
    }
    setPending((s) => new Set(s).add(intent));

    const promise = action(key)
      .then((result) => {
        keys.current.delete(intent);
        return result;
      })
      .catch((error: unknown) => {
        if (!(error instanceof ApiError && error.retryable)) keys.current.delete(intent);
        throw error;
      })
      .finally(() => {
        inFlight.current.delete(intent);
        setPending((s) => {
          const next = new Set(s);
          next.delete(intent);
          return next;
        });
      });
    inFlight.current.set(intent, promise);
    return promise;
  }, []);

  /** Forget a kept key, e.g. when the shopper changes what they are asking for. */
  const reset = useCallback((intent: string) => keys.current.delete(intent), []);

  return {
    run,
    reset,
    isPending: (intent: string) => pending.has(intent),
    /** True while any intent starting with the prefix runs, e.g. every change to one product's line. */
    isPendingPrefix: (prefix: string) => [...pending].some((i) => i.startsWith(prefix)),
    anyPending: pending.size > 0,
  };
}
