import { act, renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { deferred, networkError, problem } from '../test/fixtures';
import { formatDateTime, formatInr, istDayToUtc } from './format';
import { useIdempotentAction } from './useIdempotentAction';

describe('formatting', () => {
  it('formats rupees with the symbol, Indian grouping and two decimals', () => {
    expect(formatInr(1999)).toBe('₹1,999.00');
    expect(formatInr(10494)).toBe('₹10,494.00');
    expect(formatInr(123456.5)).toBe('₹1,23,456.50');
  });

  it('shows UTC timestamps in IST', () => {
    expect(formatDateTime('2026-04-01T06:30:00Z')).toMatch(/12:00\s?pm IST/i);
  });

  it('converts an IST calendar day to its UTC bounds', () => {
    expect(istDayToUtc('2026-04-01', 'start')).toBe('2026-03-31T18:30:00.000Z');
    expect(istDayToUtc('2026-04-01', 'end')).toBe('2026-04-01T18:29:59.999Z');
  });
});

describe('useIdempotentAction', () => {
  it('runs a double-click once and both callers get the same result', async () => {
    const { result } = renderHook(() => useIdempotentAction());
    const d = deferred<string>();
    const action = vi.fn(() => d.promise);
    let a!: Promise<string>, b!: Promise<string>;
    act(() => { a = result.current.run('add', action); b = result.current.run('add', action); });
    await act(async () => { d.resolve('ok'); await Promise.all([a, b]); });
    expect(action).toHaveBeenCalledTimes(1);
  });

  it('keeps the key after a retryable failure and drops it after success or a 4xx', async () => {
    const { result } = renderHook(() => useIdempotentAction());
    const keys: string[] = [];
    const fail = (e: unknown) => (key: string) => { keys.push(key); return Promise.reject(e); };
    const ok = (key: string) => { keys.push(key); return Promise.resolve('ok'); };

    await act(() => result.current.run('checkout', fail(networkError())).catch(() => {}));
    await act(() => result.current.run('checkout', ok));
    expect(keys[1]).toBe(keys[0]); // retry reused the key

    await act(() => result.current.run('checkout', fail(problem(409, 'CHECKOUT_REJECTED'))).catch(() => {}));
    expect(keys[2]).not.toBe(keys[1]); // new intent after success
    await act(() => result.current.run('checkout', ok));
    expect(keys[3]).not.toBe(keys[2]); // definitive rejection dropped the key
  });
});
