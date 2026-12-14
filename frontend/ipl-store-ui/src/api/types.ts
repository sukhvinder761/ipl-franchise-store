// Strongly typed mirror of the v1 API contracts (IPLStore.Application/Contracts/Requests.cs).

export type ProductType = 'jersey' | 'cap' | 'flag' | 'signed photograph' | 'other';
export type StockStatus = 'InStock' | 'LowStock' | 'OutOfStock';

export interface Product {
  id: string;
  name: string;
  type: ProductType;
  franchise: string;
  description: string;
  price: number;
  stockQuantity: number;
  isLimitedEdition: boolean;
  /** Opaque version (ETag). Sent back as If-Match by admin edits. */
  version: string;
  /** Added in v1.1: optional, so older servers may omit it. */
  stockStatus?: StockStatus | null;
}

export interface Page<T> {
  items: T[];
  continuationToken: string | null;
  pageSize: number;
  totalCount: number | null;
}

export type LineIssue = 'OUT_OF_STOCK' | 'INSUFFICIENT_STOCK' | 'UNAVAILABLE' | 'PRICE_CHANGED';

export interface CartLine {
  productId: string;
  name: string;
  franchise: string;
  quantity: number;
  addedPrice: number;
  currentPrice: number;
  lineTotal: number;
  priceChanged: boolean;
  availableStock: number;
  issue: LineIssue | null;
}

export interface Cart {
  lines: CartLine[];
  subtotal: number;
  shipping: number;
  total: number;
  requiresPriceAcceptance: boolean;
  canCheckout: boolean;
}

export interface OrderLine {
  productId: string;
  productName: string;
  franchise: string;
  unitPrice: number;
  quantity: number;
  lineTotal: number;
}

export interface Order {
  orderId: string;
  createdAtUtc: string;
  status: string;
  lines: OrderLine[];
  subtotal: number;
  shipping: number;
  total: number;
}

export interface CheckoutLineProblem {
  productId: string;
  name: string;
  reason: LineIssue;
  requested: number;
  available: number;
  addedPrice: number | null;
  currentPrice: number | null;
}

/** RFC 9457 problem details as returned by the API. */
export interface Problem {
  type?: string;
  title?: string;
  status?: number;
  detail?: string;
  code?: string;
  traceId?: string;
  correlationId?: string;
  errors?: Record<string, string[]>;
  lines?: CheckoutLineProblem[];
  currentTotal?: number;
  available?: number;
}

export interface ProductSearch {
  search?: string;
  type?: string;
  franchise?: string;
  inStock?: boolean;
  pageSize?: number;
  continuationToken?: string | null;
}
