# Design

This note explains what I built, why, what I rejected, and what breaks first as the store grows. Detailed records:
[ADR-001 architecture](docs/ADR-001-architecture.md) · [ADR-002 data model and partition keys](docs/ADR-002-data-model-partition-key.md) · [ADR-003 concurrency and idempotency](docs/ADR-003-concurrency-idempotency.md) · [ADR-004 multi-tenant evolution](docs/ADR-004-evolution.md)

## 0. Decisions at a glance

| Question | Decision | Main reason | Main cost |
|---|---|---|---|
| Architecture | Layered modular monolith (clean architecture) | Checkout needs stock and order together; one team | Scales as one unit |
| Database | Azure Cosmos DB for NoSQL | Elastic throughput, built-in partitioning, 1-RU point reads, change feed for franchise reports | Transactions only inside one partition |
| Partition keys | `catalog` `/storeId`, `carts` `/userId`, `orders` `/userId` | Atomic multi-product stock change; shopper data spreads out | One hot catalogue partition |
| Consistency | Session | Read-your-own-writes per shopper | Other shoppers may see stock a moment late (safe: ETags decide) |
| Concurrency | Optimistic (ETags) + atomic batch | No locks, works across replicas | Retries under contention |
| Idempotency | Client-generated ids stored as document ids | The database rejects duplicates | Keys kept 24 h |
| Hosting | Azure Container Apps (web public, API internal) | Two containers, autoscale, probes, no cluster to run | Less control than AKS |
| Secrets | Managed identity, Cosmos keys disabled | Nothing to leak or rotate | Local dev needs the emulator key |

## 1. Architecture and methodology

### 1.1 Runtime architecture (Azure)

```mermaid
flowchart LR
    user(["Shopper / admin<br/>browser"])
    entra["Microsoft Entra External ID<br/>(sign-in, issues JWT)"]

    subgraph rg["Azure resource group (infra/main.bicep)"]
        direction LR
        subgraph cae["Azure Container Apps environment"]
            web["Web container<br/>nginx: React SPA + /api reverse proxy<br/>external HTTPS ingress"]
            api["API container (2–10 replicas)<br/>ASP.NET Core, stateless<br/>internal ingress only"]
        end
        mi["User-assigned<br/>managed identity"]
        acr["Azure Container Registry<br/>(images tagged by commit SHA)"]
        subgraph cosmos["Azure Cosmos DB for NoSQL (Session, autoscale, keys disabled)"]
            cat[("catalog<br/>pk /storeId<br/>products, audit, checkout records")]
            carts[("carts<br/>pk /userId<br/>cart, idempotency records")]
            orders[("orders<br/>pk /userId<br/>orders with price snapshot")]
        end
        appi["Application Insights<br/>+ Log Analytics"]
    end

    user -- "HTTPS" --> web
    user -. "sign in" .-> entra
    web -- "/api/* (same origin)" --> api
    api -. "validates JWT (issuer, audience, signature)" .-> entra
    api -- "point reads, ReadMany, queries,<br/>transactional batches (If-Match)" --> cosmos
    api -- "OpenTelemetry traces, metrics, logs" --> appi
    mi -. "Cosmos data-plane RBAC" .-> cosmos
    mi -. "AcrPull" .-> acr
    api -. "runs as" .-> mi
    acr -. "image pull" .-> cae
```

- **One public entry point.** Only the web container has external ingress. The API is reachable only from inside the environment, so there is no CORS and no public API surface.
- **No secrets.** The API reaches Cosmos and ACR as a managed identity; Cosmos key auth is disabled.
- **Stateless API.** All state is in Cosmos, so any replica can serve any request and Container Apps scales replicas on concurrent requests.

### 1.2 The same system locally (`docker compose up --build`)

```mermaid
flowchart LR
    b(["Browser<br/>localhost:8080"]) --> w["web: nginx + SPA"]
    w -- "/api/*" --> a["api: ASP.NET Core<br/>Development: demo auth headers"]
    a -- "https://cosmos-emulator:8081" --> e[("Cosmos DB emulator<br/>database IPLStore<br/>catalog · carts · orders")]
```

Same images as Azure; only configuration differs (emulator key instead of managed identity, demo headers instead of Entra tokens). A fast mode swaps the emulator for the in-memory store (`docker-compose.inmemory.yml`).

### 1.3 Code structure (clean architecture)

```mermaid
flowchart TB
    subgraph apiP["IPLStore.Api (HTTP only)"]
        ep["Endpoints /api/v1"]
        mw["Auth policies · problem details · rate limits<br/>correlation id · OpenTelemetry · health checks"]
    end
    subgraph appP["IPLStore.Application (use cases)"]
        svc["CatalogService · CartService<br/>CheckoutService · OrderService · CheckoutReconciler"]
        ports["Ports: ICatalogRepository<br/>ICartRepository · IOrderRepository"]
        err["Contracts (DTOs) · typed errors"]
    end
    subgraph domP["IPLStore.Domain (no I/O)"]
        ent["Entities: Product, Cart, Order,<br/>CheckoutRecord, AuditRecord, IdempotencyRecord"]
        rules["StoreRules: quantity 1–10, price ≤ 2 decimals,<br/>page size ≤ 50, shipping"]
    end
    subgraph infP["IPLStore.Infrastructure (adapters)"]
        cos["Cosmos repositories<br/>batch · ETags · ReadMany · continuation tokens · RU metric"]
        mem["In-memory repositories<br/>(same ETag and batch rules, for tests)"]
        di["DI wiring · CosmosInitializer · reconciler worker"]
    end

    apiP --> appP
    appP --> domP
    infP --> appP
    infP --> domP
    cos -. "implements" .-> ports
    mem -. "implements" .-> ports
```

Arrows are project references: everything points toward the Domain. The Application layer has no reference to Cosmos or ASP.NET, so the compiler stops the HTTP layer from reaching the database directly, and the same service tests run against both storage adapters.

### 1.4 Request path of one call (add to cart)

```mermaid
flowchart LR
    r["PUT /api/v1/cart/items/csk-cap<br/>Idempotency-Key, quantity 3"] --> m1["Correlation id"] --> m2["Authentication<br/>(user id from token)"] --> m3["Authorization<br/>policy: shopper"] --> m4["Rate limiter<br/>(per user)"] --> e["Endpoint"] --> s["CartService<br/>validate 1–10, stock, key"] --> repo["ICartRepository / ICatalogRepository"] --> db[("Cosmos: one batch<br/>cart (If-Match) + idempotency record")]
    s -. "error" .-> pd["Problem details<br/>400 / 404 / 409 / 412 / 429"]
```

**Methodology**

| Method | Where it shows |
|---|---|
| **Clean / hexagonal architecture**: dependencies point inward; the domain knows no framework | 4 projects: `Domain` ← `Application` ← `Infrastructure`, `Api`. `Application` has no Cosmos or ASP.NET reference, enforced by project references |
| **Ports and adapters** | Repository interfaces in `Application/Abstractions`; Cosmos and in-memory adapters in `Infrastructure` |
| **Test-first for the risky rules** | Concurrency, idempotency and partial-failure tests written as executable specs; a deliberate mutation (ETag check disabled) proves they catch bugs |
| **Architecture Decision Records** | `docs/ADR-00x`: context, decision, alternatives, consequences |
| **Twelve-factor configuration** | All settings from config/environment; `appsettings.Development.json` vs Bicep-set env vars; unsafe combinations fail at startup |
| **API-first contracts** | Versioned DTOs separate from storage documents; a contract test protects v1 |
| **Defensive design for failure** | Idempotent writes, outbox, bounded retries, health probes, typed errors |

**Why not microservices?** One team, one release cadence, and checkout needs stock and order state together. Splitting catalogue, cart and order services turns one atomic write into a distributed saga with more failure modes, more infrastructure and more on-call, for no current gain. The ports are where services would split later.

**Patterns avoided:** CQRS/event sourcing (read and write models are the same), MediatR and generic repositories (indirection without behaviour), a domain-event bus (nothing consumes events yet), in-process locks (useless across replicas).

## 2. Why Cosmos DB (and what it costs)

The brief allows "Cosmos DB or any other NoSQL database". I chose Cosmos for reasons specific to this store:

| Need in this store | How Cosmos meets it |
|---|---|
| Traffic spikes on match days and limited-edition drops | Autoscale throughput (10%–100% of max RU/s, per second), no servers to size |
| Many shoppers, each with a cart and order history | Built-in partitioning: `/userId` spreads data across physical partitions with no sharding code |
| Most traffic is "get this cart / product / order" | Point reads cost 1 RU with single-digit-ms latency |
| Orders must keep the product name and price at purchase time | An order is one self-contained document with its line snapshot; no joins needed to show it |
| Product types differ (jersey sizes, photo certificates) | Schema-free documents; new fields need no migration |
| Franchise sales reports and search later (evolution) | Change feed streams every write to projections without polling |
| National audience, possible second region | Read regions and automatic failover by configuration |

**Trade-offs I accept:**
- **Transactions only within one logical partition.** That is why all products of a store share a partition (§3) and why the order is written after the stock batch (outbox, §5).
- **No joins.** Data is shaped per query: snapshots in orders, product reads by id via `ReadMany`.
- **A cost model to watch (RU).** Every operation's charge is recorded as a metric (`store.cosmos.request_charge`, tagged by operation).

**Why not the alternatives?**
- **Azure SQL:** multi-row transactions would make stock reservation simpler. Elastic scale, partitioning and the change feed are harder, and the brief asks for NoSQL.
- **MongoDB (Cosmos for MongoDB / Atlas):** works, but the native NoSQL API is the best-supported SDK for transactional batch, ETags, ReadMany and RU diagnostics.
- **Table Storage:** no multi-document transactions or flexible queries.

## 3. Data model and partition keys

| Container | Partition key | Documents | Why this key |
|---|---|---|---|
| `catalog` | `/storeId` | product, audit, checkout record | A checkout changes several products' stock **atomically**; transactional batches work only inside one logical partition |
| `carts` | `/userId` | cart, idempotency records | Cart and its idempotency record are written in one batch; every read is a point read |
| `orders` | `/userId` | order | "My orders" is single-partition, so its cost does not grow with total orders |

- **No cross-partition queries on the request path.** Listing and search query one partition; carts and orders use point reads or single-partition queries.
- **RU controls:** point reads and `ReadMany`, not `IN` queries; `carts` indexes nothing; `orders` indexes only `type` and `createdAtUtc` plus a composite sort index; total count only on page 1; continuation tokens, never `OFFSET`; autoscale.
- **TTL:** idempotency records 24 h, completed checkout records 30 days, so the catalogue partition stays small.
- **Search:** `CONTAINS(c.name, @q, true)` scans one partition. Fine for hundreds to low thousands of products; beyond that, Cosmos full-text search or Azure AI Search fed by the change feed.

## 4. Consistency level

**Session** (account default, set in Bicep). A shopper always reads their own writes (cart → checkout → order history). Correctness does **not** depend on it: stock is protected by ETag preconditions, evaluated by the server against the latest committed version. A shopper seeing slightly old stock on a list page is harmless, because checkout re-validates. Strong consistency would double read RU and rule out multi-region writes, for no gain.

## 5. Concurrency, idempotency and failure handling

```mermaid
sequenceDiagram
    participant UI as Browser
    participant API as Checkout API
    participant Cat as Cosmos catalog (/storeId)
    participant Ord as Cosmos orders (/userId)
    participant Cart as Cosmos carts (/userId)
    UI->>API: POST /checkout {orderId (client UUID), expectedTotal}
    API->>Ord: point read order (replay?)
    API->>Cat: point read checkout record (replay?)
    API->>Cart: read cart (+ETag)
    API->>Cat: ReadMany products (+ETags)
    Note over API: validate ALL lines, collect every failure,<br/>compare expectedTotal with current total
    API->>Cat: Transactional batch: create checkout record +<br/>per line: replace product (If-Match) + create audit
    alt any ETag stale (concurrent buyer or admin)
        Cat-->>API: 412, nothing written
        Note over API: backoff, re-read, re-validate (≤5 attempts)<br/>loser of the last unit gets OUT_OF_STOCK for that line
    else same orderId already committed
        Cat-->>API: 409 on checkout record, nothing written
        API-->>UI: 200 same order (Idempotent-Replayed)
    end
    Cat-->>API: committed
    API->>Ord: create order from record snapshot (idempotent)
    API->>Cart: clear cart if ETag unchanged
    API->>Cat: patch record Completed (+TTL)
    API-->>UI: 201 order
    Note over API,Ord: crash after commit → retry with same orderId<br/>or reconciler (every 30 s) finishes from the record
```

- **Never oversell:** the batch is all-or-nothing and conditional on the versions read, across any number of API replicas.
- **Partial failure:** every line is validated first; a rejection returns all failing lines, deducts nothing and keeps the cart.
- **Idempotent checkout:** the client order id is part of the checkout record id, so a duplicate fails inside the same batch and stock cannot be deducted twice, even when retries race.
- **Idempotent cart changes:** `Idempotency-Key` header; the cart and a record holding the original result are written in one batch. Same key + same payload → original result; same key + different payload → 409. Cart ETags prevent lost updates between tabs.
- **Admin edits:** `If-Match` required (428 if missing, 412 if stale); audit records are in the same batch.
- **Price changes:** the cart flags them; checkout requires `expectedTotal` to equal the new total, so a second change after acceptance is caught.
- **Reliability settings:** SDK request timeout 5 s, up to 5 retries on 429 honouring `x-ms-retry-after` (no extra Polly layer, which would multiply attempts); server request timeout 15 s → 503; throttling after retries → 503 + `Retry-After`; `/health/live` has no dependencies, `/health/ready` probes Cosmos (2 s timeout).

## 6. Scalability

### 6.1 Where load goes

| Tier | How it scales | Limit |
|---|---|---|
| Web (nginx) | Stateless; Container Apps replicas on concurrent requests | Practically none for this app |
| API | Stateless (no session, no in-process locks: ETags decide); 2–10 replicas in prod | CPU per replica; add replicas |
| `carts`, `orders` | One logical partition per shopper; Cosmos adds physical partitions as data and RU grow | Per-shopper 10k RU/s, unreachable for one person |
| `catalog` | **One logical partition per store**, by design | **10,000 RU/s and 20 GB per logical partition** |

### 6.2 Capacity of the catalogue partition (estimate)

Estimated RU charged **to the catalogue partition** for a 3-line checkout (documents about 1 KB):

| Operation | Estimate |
|---|---|
| `ReadMany` of 3 products + checkout-record point read | ~4 RU |
| Transactional batch: 1 create + 3 replaces + 3 audit creates | ~50 RU |
| Patch record to Completed | ~8 RU |
| **Total** | **~60 RU** |

`10,000 / 60 ≈ 160 checkouts per second per store` (~580,000 per hour), with product reads (1 RU each) sharing the same budget. Treat these as estimates: the `store.cosmos.request_charge` metric records the real charge per operation, and a load test against an Azure account replaces this table with measured numbers.

### 6.3 Measured locally (in-memory store, one API replica, k6 in Docker)

| Scenario | Load | Result |
|---|---|---|
| Flash sale (`loadtest/flash-sale.js`) | 300 buyers, 100 concurrent, 2 signed photos | **2 orders, stock 0, 0 unexpected responses**; 232 rejected at add-to-cart (sold out), 66 rejected at checkout (lost the race); checkout p95 ≈ 0.3 s |
| Browse and buy (`loadtest/browse-and-buy.js`) | Ramp to 50 shoppers, 70 s | 5,574 requests (~79/s), **0 failed**, all checks passed. Latency targets **missed**: list p95 424 ms (target 300 ms), checkout p95 1.92 s (target 1 s) |

The flash sale proves correctness under real HTTP concurrency. The browse latency misses most likely come from the **in-memory test store**, not the design: it serialises every operation behind one lock, and each product list deserialises every document in the catalogue partition, including the audit and checkout records that grow with every order. Cosmos uses indexed queries and partition-level concurrency instead. The run was also on a developer laptop with one API replica. So these numbers say nothing about production latency or RU cost; that needs the same scripts against an Azure account (next steps).

### 6.4 Growth plan (what I change, in order)

| Stage | Signal | Change |
|---|---|---|
| Today (1x) | – | One store partition, autoscale 1,000 RU/s max per container, 2 API replicas |
| 10x traffic | Catalogue normalized RU > 70%, 429s on `checkout.batch` | 1) Raise autoscale max. 2) Front Door CDN for the SPA and images. 3) **Per-franchise partitions** (`storeId` per franchise, ADR-004): 10 × 10k RU/s, and one team's sale cannot throttle another |
| Hot product (flash drop) | High `store.concurrency.retries` on one item | 4) For single-line purchases of hot items, use a Cosmos **Patch decrement with a filter predicate** (`stockQuantity >= n`): one write, no read-modify-write, fewer conflicts. 5) Front Door WAF rate limits / waiting room |
| 100x | A single franchise partition saturates | 6) Partition products by `/id` and replace the batch with **short stock reservations** (reserve per line, confirm or expire): a saga, accepted only when the numbers require it |
| Read-heavy growth | Search latency, catalogue size | 7) Change feed → Azure AI Search or Cosmos full-text index; extra Cosmos read region near users (`PreferredRegions` already supported) |

### 6.5 Worked example: 10 million registered users

Assumptions (mine, to be replaced by real analytics): 10% active on a big match day (1M), 20% of them in the peak hour (200k shoppers/hour), ~20 requests per visit, 3% buy.

| Load | Value |
|---|---|
| Browse requests | 200,000 × 20 / 3,600 ≈ **1,100 req/s** |
| Checkouts | 6,000 orders/hour ≈ **2/s** average, 20–50/s in spikes |

| Part | Need | Limit today | Verdict |
|---|---|---|---|
| API | ~1,100 req/s | Stateless, autoscale (max 10 in Bicep) | Raise max replicas |
| Carts, orders (`/userId`) | Spread over millions of shoppers | Cosmos adds physical partitions | Scales with users |
| Checkouts on `catalog` | ≤ 50/s × ~60 RU ≈ 3,000 RU/s | 10,000 RU/s per logical partition | Fits |
| **Browsing on `catalog`** | 1,100 req/s × 3–10 RU ≈ **3,000–11,000 RU/s** | **Same 10,000 RU/s, shared with checkout** | **Breaks first** |

So at this scale the first limit is **catalogue reads**, not checkout. In order: (1) cache product lists and product pages for 10–30 s at Front Door and in the API, which is safe because checkout re-validates price and stock; (2) per-franchise partitions (ADR-004); (3) raise autoscale and replica limits; (4) a Cosmos read region, which adds its own throughput; (5) flash-sale protection (Front Door waiting room or rate limit, Patch decrement for hot items); (6) a search index fed by the change feed. Checkout correctness is unchanged at every step.

### 6.6 Failure modes

| Failure | Behaviour |
|---|---|
| Two buyers, last unit | One wins; the other gets 409 with that line marked `OUT_OF_STOCK`; no order, cart kept |
| Flash sale contention | ≤ 5 attempts per checkout; then 409 `HIGH_CONTENTION` + `Retry-After`; retrying the same order id is safe |
| Cosmos throttling (429) | SDK retries with server back-off; then 503 + `Retry-After`; nothing half-written (batch is atomic) |
| Cosmos unavailable | Readiness probe fails → no traffic to that replica; requests get 503; UI keeps the cart and offers retry with the same keys |
| API crash after stock commit | Order completed by retry (same order id) or by the reconciler within about a minute; stock never deducted twice (tested) |
| Lost response / double-click | Same order id or idempotency key → original result |
| Replica restart | Stateless: in-flight requests fail and are retried by the client with the same keys |
| Region outage | Today: single region (documented). Next: Cosmos read region + automatic failover, second Container Apps environment behind Front Door |

## 7. API design

- **Versioning:** URL segment `/api/v1` and an `api-version` response header; breaking changes go in `/api/v2` alongside v1.
- **Backwards-compatible change made:** `stockStatus` (`InStock` / `LowStock` / `OutOfStock`) added to products as an optional v1.1 field. Existing clients are protected because nothing was removed, renamed or retyped, JSON clients ignore unknown fields, and the UI falls back to `stockQuantity` if it is absent. `ApiContractTests.V1_product_contract_keeps_all_original_fields_and_adds_stockStatus` fails the build if a v1 field disappears.
- **Errors:** RFC 9457 problem details with a stable `code`, `traceId` and `correlationId`; checkout rejections add `lines[]` and `currentTotal`.
- **Pagination:** opaque continuation tokens, page size capped at 50, stable order (`createdAtUtc, id`).
- **Rate limits (per user, or per IP when anonymous):** search 120/min sliding window; checkout token bucket of 5, refilled 1 per 10 s; 429 with computed `Retry-After`. Per replica; a global limit belongs at Front Door.

## 8. Security

- **Authentication:** Microsoft Entra External ID issues JWTs; the API validates issuer, audience, signature and lifetime. The user id comes from the token (`oid`/`sub`), never from a parameter.
- **Authorization:** policy `shopper` (authenticated) for cart, checkout and orders; policy `catalog-admin` (app role `catalog.admin`) for price and stock. Carts and orders are keyed by the token's user id, so a shopper cannot reach another's data (tested).
- **Local demo auth** (`X-Demo-User`) throws at startup outside Development/Testing. The UI passes identity through one seam (`createApiClient({ getAuthHeaders })`), where MSAL `acquireTokenSilent` plugs in.
- **Secrets:** none in Azure. Managed identity + Cosmos data-plane RBAC; Cosmos key auth disabled. Key Vault is added with the first third-party secret (e.g. a payment gateway).
- **Input validation** at the boundary: client ids `[A-Za-z0-9_-]{8,64}` (they become document ids), bounded strings, prices ≤ 2 decimals, parameterised queries only.
- **Logs:** ids, counts, status codes and RU, never tokens, bodies or personal data; 5xx never return exception text.
- **Web tier:** CSP, `X-Frame-Options: DENY`, `nosniff`, `no-referrer`; HSTS on the API; containers run as non-root.

## 9. Observability

- Structured JSON logs with scopes; every line carries the correlation id (from `X-Correlation-ID` or generated, echoed in responses and problem details).
- OpenTelemetry traces (ASP.NET Core, HttpClient, Cosmos SDK, a `checkout` span) and metrics, exported to Application Insights or OTLP.
- Metrics: `store.checkout.committed`, `store.checkout.rejected`, `store.concurrency.retries`, `store.idempotent.replays`, `store.cosmos.request_charge` (RU by operation).
- Alerts: checkout rejection rate, concurrency retries per checkout, Cosmos normalized RU % on the catalogue partition and 429s, reconciler completions (should be about 0).

## 10. Azure services and deployment

| Need | Chosen | Rejected, and why |
|---|---|---|
| Database | **Cosmos DB for NoSQL** (Session, autoscale, continuous backup, keys disabled) | See §2 |
| Hosting | **Azure Container Apps**: web external ingress, API internal only | *App Service:* fine for one app, more setup for two containers with internal-only networking. *AKS:* cluster operations without a need. *Functions:* a request/response API with a long-lived SDK client suits containers better |
| Images | **Azure Container Registry**, pulled with managed identity | Docker Hub: public, rate-limited, separate credentials |
| Identity to Azure | **User-assigned managed identity** + Cosmos data-plane RBAC | Keys in Key Vault: still a secret to rotate and leak |
| Shopper sign-in | **Entra External ID** | Custom credential store: never build your own |
| Telemetry | **Application Insights** + Log Analytics via OpenTelemetry | Vendor-only SDK: OTel keeps it portable |
| Not used yet | Key Vault, Service Bus, Event Grid, Redis, API Management, Front Door, AI Search | No secrets (Key Vault); nothing asynchronous yet (Service Bus / Event Grid); 1-RU point reads and stale-price risk (Redis); one API, one client (APIM); production edge step (Front Door); catalogue too small (AI Search). Each has a trigger in §6.4 or §12 |

**Path to production**

```mermaid
flowchart LR
    dev["Developer push / PR"] --> ci
    subgraph ci["CI: .github/workflows/ci.yml (every PR)"]
        b["Build, warnings as errors"] --> t["Unit + API tests"]
        b --> ct["Cosmos integration tests<br/>(emulator service container)"]
        b --> ft["Frontend tests + build"]
        t --> img["Build API and web images"]
        ft --> img
    end
    img --> gate{"Merge to main +<br/>manual 'deploy' run"}
    gate --> cd
    subgraph cd["Deploy: .github/workflows/deploy.yml"]
        login["Azure login via OIDC<br/>(no stored secret)"] --> infra["Bicep: Cosmos, ACR, identity,<br/>App Insights, Container Apps env"]
        infra --> push["az acr build<br/>images tagged with commit SHA"]
        push --> apps["Bicep: web + API container apps<br/>with probes and scale rules"]
        apps --> smoke["Smoke test<br/>GET /api/v1/products"]
    end
    smoke --> live(["Live revision"])
    live -. "rollback: redeploy previous SHA" .-> apps
```

1. **CI** (`.github/workflows/ci.yml`, every PR): build with warnings as errors; unit, API, Cosmos-emulator and frontend tests; build both images.
2. **Deploy** (`.github/workflows/deploy.yml`, manual per environment): GitHub → Azure via **OIDC** (no stored secret) → Bicep shared infrastructure → `az acr build` images tagged with the commit SHA → Bicep deploys both apps → smoke test.
3. **Infrastructure as code** (`infra/main.bicep`): Cosmos account, database, 3 containers (keys, indexing, TTL, autoscale), ACR, managed identity with AcrPull and Cosmos Data Contributor, Container Apps environment and apps with probes and scale rules, Log Analytics and Application Insights.
4. **Rollback:** redeploy the previous SHA; Container Apps keeps prior revisions.

## 11. Assumptions, extra scenarios, limitations, next steps

**Assumptions**
- One store (`ipl-main`) sells all 10 franchises' merchandise; franchise stores are design-only (§12).
- Prices are INR, tax-inclusive, ≤ 2 decimals. Shipping (my assumption): free from ₹999.00, else ₹99.00. Walkthrough orders ship free, so its totals are unchanged.
- Checkout confirms the order; payment and fulfilment are out of scope.
- At most 40 different products per cart, which keeps the checkout batch (1 + 2 per line) under Cosmos's 100-operation limit.
- Stock is checked at add-to-cart but **not reserved**; the first to check out wins, so abandoned carts never lock limited editions.
- Shoppers are identified by their identity-provider id; one cart per shopper.

**Extra scenarios handled beyond the minimum**
- Crash between stock commit and order write (outbox + reconciler, tested).
- Concurrent duplicate checkouts (8 at once → one order, tested); flash sale of 300 buyers for 2 units over HTTP (load test).
- Two tabs editing the cart at once (no lost update).
- Idempotency key reused with a different payload → 409.
- A late retry of "remove" does not delete a line added again afterwards.
- Changing quantity does not silently accept a new price; a second price change after acceptance is caught.
- Product deactivated while in a cart → `UNAVAILABLE`, checkout blocked.
- Missing `If-Match` → 428 instead of an unconditional overwrite.
- Order date filter picked in IST and converted to UTC day bounds.
- Per-client rate limits, so one abuser cannot lock out everyone.

**Known limitations**
- Verified on the Cosmos DB **emulator**, not yet on an Azure account. The 5 integration tests and the full walkthrough pass on the emulator; the in-memory store is used for fast unit/API tests and local demos.
- The Cosmos SDK is pinned to 3.54.0: 3.65.0 sends serialization-format flags the emulator rejects on every query (details in `docs/VERIFICATION.md`). Upgrading needs a re-test.
- RU capacity figures are estimates until a load test runs against an Azure account.
- No admin UI; price and stock changes go through the API.
- The UI uses demo identity headers; MSAL sign-in plugs into `getAuthHeaders`.
- Rate limits are per replica.
- Single region.
- Bicep and the workflows have not yet been run against a subscription; first step is `az deployment group what-if`.

**Next with more time**
1. Run both load tests against an Azure account and replace §6.2 with measured RU and latency.
2. Payment: `PendingPayment` → `Confirmed`, stock held for 10 minutes by an expiring reservation, idempotent payment webhooks.
3. Admin UI for catalogue and audit, with the same If-Match conflict handling.
4. Front Door + WAF; change feed → search index and franchise sales projections.

## 12. Evolution: each franchise runs its own store (design only)

Full plan in [ADR-004](docs/ADR-004-evolution.md).

- **Tenant = franchise; `storeId` = tenant id.** The catalogue is already partitioned by `/storeId`, so each franchise becomes its own logical partition with no schema change. Isolation and the 10k RU/s ceiling become per franchise.
- **Orders and carts:** hierarchical partition key `/storeId, /userId`. Shopper history stays single-partition; franchise sales reports become a prefix query instead of a fan-out.
- **API:** `/api/v1/stores/{storeId}/...`; middleware resolves the store from a registry into `StoreContext` (which every repository already uses). The current `/api/v1/products` stays as an all-franchise view.
- **Authorization:** the tenant comes from the route and is checked against token claims, never trusted from the client. Per-store roles (`catalog.admin`, `reports.read`); a separate audited platform-admin role; cross-tenant access returns 404; a dedicated test suite checks every endpoint for leakage.
- **Reports:** change feed → per-franchise daily aggregates; Synapse Link / Fabric for ad-hoc analysis.
- **Migration:** ship tenant-aware code with one tenant → copy products to franchise partitions with the change feed → verify counts and stock per franchise → switch per franchise with a feature flag (rollback = flip it back) → old store read-only. Orders keep their snapshots and gain `storeId`; a cross-franchise cart becomes one sub-order per franchise.
- **First step:** carry the tenant id end to end (route → token → `StoreContext` → repositories) with isolation tests, while there is still one tenant. It is cheap now and every later step depends on it.
