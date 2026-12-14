# ADR-002: Three containers, partitioned by what must be atomic

**Status:** Accepted

## Context
Cosmos DB transactions (transactional batches) are limited to **one logical partition**, at most 100 operations and 2 MB. A logical partition is capped at 10,000 RU/s and 20 GB. Requirements that drive the model:
- A checkout must deduct stock for several products atomically, or not at all.
- Each cart change must be applied and recorded as applied in one step (idempotency).
- Order history per user must stay cheap as total orders grow.
- No cross-partition queries on the request path.

## Decision

| Container | Key | Contents | Indexing | TTL |
|---|---|---|---|---|
| `catalog` | `/storeId` | products, audit records, checkout records | default + composite `(createdAtUtc DESC, id DESC)` | completed checkout records 30 days |
| `carts` | `/userId` | cart (`id = "cart"`), idempotency records | none (point reads only) | idempotency records 24 h |
| `orders` | `/userId` | orders (`id` = client order id) | `type`, `createdAtUtc`, composite sort | none |

- All documents carry `type` and UTC `createdAtUtc` in a fixed-width ISO format, so string range filters sort correctly.
- Orders embed line snapshots (name, unit price, quantity), so later catalogue changes never alter them.
- Session consistency (see ADR-003 for why correctness does not depend on it).
- Autoscale throughput per container (max 1,000 RU/s, scales down to 100).
- Provisioned by `infra/main.bicep` in Azure and by `CosmosInitializer` locally.

## Alternatives considered
- **Single container keyed by `/storeId` for everything** (the first draft): cart, order and audit writes all compete for one partition's 10k RU/s and 20 GB, and order history becomes a filter inside a huge partition. Rejected: it puts every write in the hot partition, not just stock.
- **Products keyed by `/id`:** spreads load perfectly, but no multi-product transaction exists. Checkout would need per-product reservations with compensation (a saga). This is the right move at very high scale (ADR-004), not now.
- **Orders keyed by `/storeId`:** good for store reports, bad for "my orders" (filter inside a large partition). Reports are better served by the change feed.
- **Hierarchical key `/storeId, /userId` on orders now:** useful once there are many stores (ADR-004), unnecessary with one.

## Consequences
- **Hot partition:** every checkout writes to the one `catalog` partition. At an estimated ~60 RU per 3-line checkout charged to that partition (DESIGN.md §6.2), the ceiling is roughly 160 checkouts/second for the whole store, to be confirmed with the `store.cosmos.request_charge` metric under load. That is acceptable for this domain and observable (normalized RU consumption, 429s). The mitigation path is per-franchise partitions (ADR-004), then per-product partitions with reservations.
- **The order is written after the stock batch,** in another container, so it is not in the same transaction. This is handled with an outbox record (ADR-003).
- **Storage in `catalog`** grows with audit records; TTL keeps checkout records bounded, and audit can move to its own container if needed.
- **Every request-path query is single-partition;** RU cost per page is independent of data size.
