# ADR-004: Evolution to per-franchise stores (multi-tenancy), design only

**Status:** Proposed (not built)

## Context
Each franchise will run its own store: its own catalogue, stock and sales reports, with data isolated from other franchises. Today there is one store (`storeId = ipl-main`) selling every franchise's products. Shoppers may still want to browse several franchises.

## Decision (proposed)

### Data model and partition keys
- **Tenant = franchise; `storeId` = tenant id** (`mi`, `csk`, ...). The `catalog` container is already partitioned by `/storeId`, so each franchise's products, audit and checkout records become their own logical partition. Isolation and throughput limits become per franchise: an MI flash sale cannot throttle CSK, and the 10k RU/s ceiling applies to each franchise separately.
- **Orders and carts:** new containers with a **hierarchical partition key `/storeId, /userId`**. A shopper's history in one store is a single-partition query; a franchise's sales report is a prefix query on `storeId` (no full fan-out).
- **Sales reports:** change feed → per-franchise daily aggregate documents (revenue, units by product). Reports read aggregates, never scan orders on the request path. Synapse Link / Fabric mirroring for ad-hoc analytics.
- **Isolation tiers:** shared containers with partition isolation by default; a franchise that needs it (contract, data residency, very high volume) gets a dedicated container or account. Repositories resolve the container per tenant from a store registry, so this is configuration, not code.

### API
- Tenant in the route: `/api/v1/stores/{storeId}/products`, `/stores/{storeId}/cart`, `/stores/{storeId}/checkout`, `/stores/{storeId}/admin/...`, `/stores/{storeId}/reports/sales`.
- Middleware resolves `{storeId}` against a **store registry** (active, display name, isolation tier) and sets `StoreContext`. That type already exists and every repository already takes the store from it, never from request bodies.
- Existing `/api/v1/products` stays as an aggregated "all franchises" read (fan-out across registered stores, cached) for backwards compatibility; new behaviour is additive.
- A cross-franchise cart becomes one sub-order per franchise (each store owns its stock and sales), grouped under one customer checkout.

### Authorization
- Shoppers: authenticated user; carts and orders keyed by `(storeId, userId)`.
- Franchise staff: Entra app roles plus a `stores` claim (or group membership): `catalog.admin` and `reports.read` apply only when the route's `storeId` is in the user's stores. Enforced by one authorization handler, not per endpoint.
- Platform admin is a separate role and is audited.
- Cross-tenant access returns **404** (not 403), so tenant ids cannot be probed. A dedicated test suite runs every endpoint as tenant A against tenant B's data.

### Migration of existing data
1. Ship tenant-aware code first, with `ipl-main` as the only registered store (no behaviour change).
2. Map each product to its franchise (already a field). Copy products and current stock to the franchise's `storeId` with a change-feed processor; the source stays the system of record during the copy.
3. Freeze catalogue writes briefly per franchise, verify counts, stock totals and checksums per franchise, then flip that franchise's reads and writes with a feature flag. Roll out one franchise at a time; rollback = flip the flag.
4. Historical orders keep their snapshots. Backfill `storeId` per order line and copy orders into the new containers (old ones read-only). Carts are short-lived: let them drain, or rebuild them on first access.
5. Retire `ipl-main` writes; keep the data read-only for audit.

## What I would do first
Introduce the tenant id end to end (route → token claims → `StoreContext` → repositories), plus the cross-tenant isolation tests, while there is still exactly one tenant. It is cheap now, every later step depends on it, and it exposes every place that silently assumed one store before any data moves.

## Alternatives considered
- **Database or account per franchise from day one:** strongest isolation and simple per-tenant cost reporting, but 10 sets of infrastructure to operate and migrate. Kept as an opt-in tier.
- **Tenant as a filter field inside one big partition:** a missing filter leaks data and every tenant shares one partition's throughput. Rejected.
- **Tenant from a request header or body:** spoofable. The tenant must come from the route, validated against the token.

## Consequences
- Isolation is enforced in the partition key, the authorization handler and the tests, not only in query filters.
- Platform-wide analytics need the change feed or analytical store, since tenants no longer share a partition.
- Per-franchise cost visibility via RU metrics per partition key / container.
