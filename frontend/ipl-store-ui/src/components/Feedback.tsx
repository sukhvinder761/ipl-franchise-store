import type { ReactNode } from 'react';
import type { ApiError } from '../api/client';
import type { LineIssue } from '../api/types';

/** Plain-language message for an API error, keyed on the stable error code (never on server message text). */
export function describeError(error: ApiError): string {
  switch (error.code) {
    case 'INSUFFICIENT_STOCK':
      return error.problem.available === 0 ? 'Sorry, that item is out of stock.' : `Only ${error.problem.available} left in stock.`;
    case 'CHECKOUT_REJECTED':
      return error.problem.detail ?? 'Some items cannot be fulfilled.';
    case 'VALIDATION_FAILED':
      return Object.values(error.problem.errors ?? {}).flat().join(' ') || 'Please check your input.';
    case 'RATE_LIMITED':
      return `Too many requests. Please wait ${error.retryAfterSeconds ?? 'a few'} seconds and retry.`;
    case 'HIGH_CONTENTION':
      return 'This item is in high demand. Please retry; you will not be charged twice.';
    case 'NOT_FOUND':
      return 'We could not find that.';
    default:
      if (error.status === 0) return 'We could not reach the store. Check your connection and retry.';
      if (error.status >= 500) return 'Something went wrong on our side. Please retry.';
      return error.message;
  }
}

export function issueText(issue: LineIssue, available: number): string {
  switch (issue) {
    case 'OUT_OF_STOCK': return 'Out of stock. Remove this item to continue.';
    case 'INSUFFICIENT_STOCK': return `Only ${available} available. Reduce the quantity to continue.`;
    case 'UNAVAILABLE': return 'No longer available. Remove this item to continue.';
    case 'PRICE_CHANGED': return 'Price changed since you added it.';
  }
}

/** role="alert" makes screen readers announce the error as soon as it appears. */
export function ErrorAlert({ error, onRetry, children }: { error: ApiError; onRetry?: () => void; children?: ReactNode }) {
  return (
    <div className="alert error" role="alert">
      <div>
        <p>{describeError(error)}</p>
        {children}
      </div>
      {onRetry && <button type="button" className="outline" onClick={onRetry}>Retry</button>}
    </div>
  );
}

export function Loading({ label }: { label: string }) {
  return <p className="muted center" role="status" aria-live="polite">{label}</p>;
}

export function Notice({ children }: { children: ReactNode }) {
  return <div className="alert success" role="status">{children}</div>;
}
