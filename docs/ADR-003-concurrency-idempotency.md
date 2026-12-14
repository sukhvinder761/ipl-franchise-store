# ADR-003: Optimistic concurrency, client-generated ids and a checkout outbox

**Status:** Accepted

## Context
- Two shoppers can buy the last signed photo at the same moment; stock must never go below zero.
- Networks drop responses; users double-click. A retried cart change or checkout must have exactly one effect and return the original result.
- Admin price/stock edits can collide with each other and with checkouts.
- The API runs on several replicas, so in-process locks protect nothing.

## Decision
1. **Optimistic concurrency with ETags everywhere state is read then written.** Products, carts and admin edits use `If-Match`. A conflict is never applied silently: the service re-reads and re-validates (checkout, cart, up to 5 attempts with jittered backoff), or returns 412 to the caller (admin, who must decide with fresh data). Missing `If-Match` on an admin edit returns 428.
2. **Checkout = one transactional batch in the catalogue partition:** create checkout record + conditional replace of every product + audit record per product. All-or-nothing: if any ETag is stale, nothing changes. Every line is validated first and all failing lines are returned together.
3. **Client-generated ids are the idempotency keys.** The order id (checkout) and the `Idempotency-Key` header (cart) are generated in the browser once per user intent and reused on retry. They are part of document ids, so the database's uniqueness check, not application code, rejects a duplicate, even across replicas and concurrent requests.
4. **Cart idempotency records store the original response** and are written in the same batch as the cart. Same key + same payload → original result (`Idempotent-Replayed: true`); same key + different payload → 409.
5. **Transactional outbox for the order.** The checkout record holds the full order snapshot. After commit, the order is created (idempotent), the cart is cleared only if unchanged, and the record is marked completed. A retry or the reconciler (every 30 s) finishes any checkout left pending by a crash.
6. **Price changes require the shopper to send back the total they accepted** (`expectedTotal`); a mismatch is rejected with the current total.

## Alternatives considered
- **Pessimistic locks / leases** (lock document or blob lease per product): serialise every checkout on that product and leave stuck locks after crashes. Optimistic concurrency only costs a retry when there is an actual conflict.
- **Atomic decrement with Cosmos Patch (`Increment -n`) plus a filter predicate `FROM c WHERE c.stockQuantity >= n`:** fewer RU and no read-modify-write, and a good choice for single-product updates. Rejected for checkout because it does not combine naturally with validating price changes and collecting all failing lines, and the batch already gives atomicity. Kept as an optimisation note for hot products.
- **Server-generated order ids:** a retry after a lost response cannot be matched to the first attempt, so duplicates appear.
- **Stock reservation at add-to-cart:** guarantees the item at checkout, but abandoned carts lock limited editions. Better as a short reservation during payment (next steps).
- **Distributed transaction across containers:** not available in Cosmos; the outbox gives the same outcome with idempotent steps.

## Consequences
- Proven by tests: 25 concurrent buyers for 5 units → exactly 5 orders; 8 concurrent duplicate checkouts → one order; 3 concurrent admin edits with one version → one applied, one audit; crash after commit → recovered with no double deduction. Disabling the ETag check makes these tests fail.
- Under extreme contention on one product, retries add latency; after 5 attempts the API returns 409 `HIGH_CONTENTION` with `Retry-After`. The same order id stays safe to retry.
- Orders appear at most about a minute late in the crash case (reconciler interval), never twice.
- Idempotency keys older than 24 hours are treated as new requests.
