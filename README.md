# IPL Franchise Merchandise Store

Online store for official IPL merchandise: catalogue, search, cart, checkout and order history.

- **Backend:** ASP.NET Core 10 Web API, Azure Cosmos DB (.NET SDK v3), layered Domain / Application / Infrastructure / Api.
- **Frontend:** React 19 + TypeScript (Vite), typed API client, React Router.
- **Tests:** xUnit (unit, API, Cosmos integration), Vitest + Testing Library + axe-core.
- **Delivery:** Dockerfiles, Docker Compose, GitHub Actions CI, Bicep for Azure (Container Apps + Cosmos DB).

Design and trade-offs: [DESIGN.md](DESIGN.md) and the ADRs in [docs/](docs/).
Assumptions, extra scenarios, limitations and next steps: [DESIGN.md §11](DESIGN.md#11-assumptions-extra-scenarios-limitations-next-steps).

## Where to find each deliverable

| Deliverable | Location |
|---|---|
| Complete source code | `src/` (API, layered), `frontend/ipl-store-ui/` (React) |
| Setup, run and test instructions | This README, §1–§2 |
| Code that creates the Cosmos DB database and containers, with partition keys | Local: [`CosmosSetup.cs`](src/IPLStore.Infrastructure/Cosmos/CosmosSetup.cs) (`CosmosInitializer`). Azure: [`infra/main.bicep`](infra/main.bicep). Keys: `catalog` `/storeId`, `carts` `/userId`, `orders` `/userId`, explained in [DESIGN.md §3](DESIGN.md#3-data-model-and-partition-keys) and [ADR-002](docs/ADR-002-data-model-partition-key.md) |
| Unit tests | [`tests/IPLStore.UnitTests`](tests/IPLStore.UnitTests) (61) |
| API tests | [`tests/IPLStore.Api.Tests`](tests/IPLStore.Api.Tests) (16) |
| Integration tests incl. concurrency (real Cosmos DB) | [`tests/IPLStore.Cosmos.IntegrationTests`](tests/IPLStore.Cosmos.IntegrationTests) (5); concurrency also in `CheckoutServiceTests` and `loadtest/flash-sale.js` |
| Front-end component tests | [`frontend/ipl-store-ui/src/**/*.test.ts(x)`](frontend/ipl-store-ui/src) (27, incl. accessibility) |
| DESIGN.md | [DESIGN.md](DESIGN.md), with architecture, sequence and CI/CD diagrams |
| ADRs: architecture, data model and partition key, concurrency and idempotency, evolution | [ADR-001](docs/ADR-001-architecture.md), [ADR-002](docs/ADR-002-data-model-partition-key.md), [ADR-003](docs/ADR-003-concurrency-idempotency.md), [ADR-004](docs/ADR-004-evolution.md) |
| Assumptions, extra scenarios, known limitations, next steps | [DESIGN.md §11](DESIGN.md#11-assumptions-extra-scenarios-limitations-next-steps) |
| AI tools used and where they helped | [AI-USAGE.md](AI-USAGE.md) |
| Docker Compose (optional) | [`docker-compose.yml`](docker-compose.yml) (Cosmos emulator), [`docker-compose.inmemory.yml`](docker-compose.inmemory.yml) |
| CI pipeline (optional) | [`.github/workflows/ci.yml`](.github/workflows/ci.yml); deployment: [`deploy.yml`](.github/workflows/deploy.yml) |
| What has been verified and how | [docs/VERIFICATION.md](docs/VERIFICATION.md) |

---

## 1. Run it

### Option A: one command (Docker, on the Cosmos DB emulator)

```bash
docker compose up --build
```

This starts three containers: the **Azure Cosmos DB emulator**, the API, and the nginx web tier. The API waits until the emulator is ready, then creates database `IPLStore`, its containers and the seed data. Open **http://localhost:8080** when `docker compose ps` shows `api` as healthy.

- First start takes **1–3 minutes** (the emulator starts its partitions) and needs about **3 GB of RAM** for Docker.
- The API log confirms the store: `Storage: Azure Cosmos DB at https://cosmos-emulator:8081, database IPLStore`.
- Inspect the data in the emulator's Data Explorer: https://localhost:8081/_explorer/index.html (accept the self-signed certificate).
- No key setup: compose uses the emulator's fixed, publicly documented key, which only works against a local emulator.
- Data lives as long as the emulator container. Start clean, or recover if the emulator stops (the Linux emulator is an evaluation build and occasionally exits on long runs):

  ```bash
  docker compose down -v
  docker compose up -d
  ```

  Restarting only the emulator container does not work: it crashes when restarted in place or with data persistence on (tested), so a fresh start is the supported path.
- Run only **one** Cosmos emulator at a time; a second copy competes for CPU and memory and makes both crash (`docker ps` should show one `azure-cosmos-emulator`).

Fast mode without the emulator (in-memory store with the same ETag and atomic-batch rules; data is lost on restart):

```bash
docker compose -f docker-compose.yml -f docker-compose.inmemory.yml up --build
```

### Option B: from source

Prerequisites: .NET 10 SDK, Node.js 20+.

```bash
# Terminal 1: API on http://localhost:5080 (Development = in-memory store, demo auth)
dotnet run --project src/IPLStore.Api

# Terminal 2: UI on http://localhost:5173 (Vite proxies /api to the API)
cd frontend/ipl-store-ui
npm install
npm run dev
```

To use the Cosmos emulator from source:

```bash
docker run -p 8081:8081 mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:latest
cd src/IPLStore.Api
dotnet user-secrets set "Cosmos:Key" "<emulator key>"
dotnet run --launch-profile cosmos-emulator
```

On startup (Development only) the API creates database `IPLStore` with containers `catalog` (`/storeId`), `carts` (`/userId`) and `orders` (`/userId`), and seeds 32 products across all 10 franchises. In Azure the same resources are created by [infra/main.bicep](infra/main.bicep).

### Demo identities

Local runs use a development-only header scheme so you can switch shoppers. It is refused at startup outside `Development`/`Testing`; deployed environments use Microsoft Entra ID JWTs.

| Header | Meaning |
|---|---|
| `X-Demo-User: asha` | The shopper (the UI sets it from the "Shopper (demo)" picker) |
| `X-Demo-Roles: catalog.admin` | Grants the admin role for price/stock changes |

---

## 2. Test it

```bash
dotnet test IPLStore.sln                 # unit + API tests (Cosmos tests skip without an emulator)
cd frontend/ipl-store-ui && npm test     # component, client-contract and accessibility tests
```

Cosmos DB integration tests (real transactional batch, ETags, continuation tokens):

```bash
export IPLSTORE_COSMOS_ENDPOINT=https://localhost:8081
export IPLSTORE_COSMOS_KEY="<emulator key>"
dotnet test tests/IPLStore.Cosmos.IntegrationTests
```

Wait until the emulator logs `Started` (1–3 minutes) before running them. All 5 pass against the classic emulator with the pinned SDK (3.54.0; see [docs/VERIFICATION.md](docs/VERIFICATION.md) for why it is pinned).

Use the classic emulator image (`:latest`) or the Windows emulator. The vNext image does not enforce `If-Match` inside transactional batches ([emulator issue #319](https://github.com/Azure/azure-cosmos-db-emulator-docker/issues/319)), which would make the concurrency tests pass for the wrong reason.

| Suite | Covers |
|---|---|
| `IPLStore.UnitTests` | Business rules at boundaries (stock 1, qty 1/10/11), concurrent checkouts never oversell, concurrent admin edits (one wins), idempotent cart and checkout, partial failure leaves no trace, crash-after-commit recovery, pagination over 230 products, order history ordering and date range |
| `IPLStore.Api.Tests` | Full walkthrough over HTTP, problem details (400/404/409/412/428/429), auth (401/403, order ownership), rate limiting per client, v1 contract stability, double-submitted checkout |
| `IPLStore.Cosmos.IntegrationTests` | Same guarantees against real Cosmos DB |
| Frontend (Vitest) | Typed client contract, double-submit and retry safety, loading/error/conflict states, price-change acceptance, IST formatting, axe accessibility checks |

---

## 3. Walkthrough (from the brief)

1. Shop → set "Per page" to 2 → MI Jersey ₹1,999.00 and CSK Cap ₹499.00, total count, "Next page".
2. Type **Cap** + franchise **Chennai Super Kings** → one result, in stock.
3. As **Asha**: add 2 MI Jerseys (₹3,998.00), 3 CSK Caps (₹5,495.00), 1 KKR Signed Photo; double-click adds it once (₹10,494.00).
4. Ravi and Asha both check out for the last photo → one order succeeds; the other is told which line is out of stock, no order is created and the cart is kept.
5. Retrying Asha's checkout with the same order id returns the same order (`200`, `Idempotent-Replayed: true`).
6. Admin raises the CSK Cap price to ₹549.00 (API call below) → Asha's order history still shows ₹499.00 per cap.

```bash
ETAG=$(curl -si http://localhost:5080/api/v1/products/csk-cap | grep -i '^etag' | cut -d' ' -f2 | tr -d '\r')
curl -X PUT http://localhost:5080/api/v1/admin/products/csk-cap \
  -H "X-Demo-User: admin" -H "X-Demo-Roles: catalog.admin" -H "If-Match: $ETAG" \
  -H "Content-Type: application/json" -d '{"price":549.00,"stockQuantity":97,"reason":"Season price"}'
```

`tests/IPLStore.Api.Tests/WalkthroughApiTests.cs` runs these steps automatically.

### Load tests (k6)

Run the API in Development with rate limits raised (all virtual users share one IP), then:

```bash
# Flash sale: 300 buyers race for 2 signed photos. Fails if more than 2 orders or stock is not 0.
docker run --rm -i -v "$PWD/loadtest:/scripts" grafana/k6 run \
  -e BASE_URL=http://host.docker.internal:5080/api/v1 -e STOCK=2 -e BUYERS=300 /scripts/flash-sale.js

# Normal mix: browse, search, add to cart, checkout; ramps to 50 shoppers.
docker run --rm -i -v "$PWD/loadtest:/scripts" grafana/k6 run \
  -e BASE_URL=http://host.docker.internal:5080/api/v1 -e PEAK_VUS=50 /scripts/browse-and-buy.js
```

Results and how to read them: [DESIGN.md §6.3](DESIGN.md#63-measured-locally-in-memory-store-one-api-replica-k6-in-docker). Against Cosmos DB, the RU cost of each operation is the `store.cosmos.request_charge` metric.

---

## 4. API (v1)

OpenAPI document in Development: `GET /openapi/v1.json`.

| Method | Path | Notes |
|---|---|---|
| GET | `/api/v1/products?search=&type=&franchise=&inStock=&pageSize=&continuationToken=` | Anonymous, rate-limited. `pageSize` ≤ 50. `totalCount` on the first page |
| GET | `/api/v1/products/{id}` | Returns `ETag` |
| GET | `/api/v1/cart` | Lines flag `priceChanged` and stock `issue` |
| PUT | `/api/v1/cart/items/{productId}` | Body `{ "quantity": 1-10 }`. Header `Idempotency-Key` (required) |
| DELETE | `/api/v1/cart/items/{productId}` | Header `Idempotency-Key` (required) |
| POST | `/api/v1/checkout` | Body `{ "orderId": "<client uuid>", "expectedTotal": 10494.00 }`. `201` first time, `200` + `Idempotent-Replayed` on retry. Rate-limited |
| GET | `/api/v1/orders?fromUtc=&toUtc=&pageSize=&continuationToken=` | Newest first |
| GET | `/api/v1/orders/{orderId}` | Own orders only |
| PUT | `/api/v1/admin/products/{id}` | Role `catalog.admin`. `If-Match` required (428 if missing, 412 if stale) |
| GET | `/api/v1/admin/products/{id}/audit` | Price/stock audit trail |
| GET | `/health/live`, `/health/ready` | Liveness (process), readiness (Cosmos reachable) |

Every error is RFC 9457 problem details with a stable `code`, `traceId` and `correlationId`.

---

## 5. Repository layout

```
src/
  IPLStore.Domain/          Entities and pure business rules (no I/O)
  IPLStore.Application/     Use cases (catalog, cart, checkout, orders), contracts, errors, repository ports
  IPLStore.Infrastructure/  Cosmos DB repositories + initializer, in-memory store, DI wiring, background reconciler
  IPLStore.Api/             HTTP endpoints, auth, problem details, rate limits, telemetry
frontend/ipl-store-ui/      React app, nginx config, Dockerfile
tests/                      Unit, API and Cosmos integration tests
loadtest/                   k6 scripts: flash sale and browse-and-buy
infra/                      Bicep for Azure (Cosmos DB, Container Apps, ACR, App Insights, identity)
docs/                       Architecture decision records
.github/workflows/          CI (build + test) and deploy
```

## 6. Configuration per environment

| Setting | Development | Azure |
|---|---|---|
| `Storage:Provider` | `InMemory` (or `Cosmos` via the `cosmos-emulator` profile) | `Cosmos` |
| `Cosmos:UseManagedIdentity` | `false` (emulator key via user-secrets) | `true` (no keys exist) |
| `Cosmos:CreateIfNotExists` | `true` | `false` (Bicep owns the schema) |
| `Auth:Mode` | `Development` (demo headers) | `Jwt` (Entra ID authority + audience) |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | unset | set by Bicep |

Secrets are never committed: the emulator key goes in user-secrets or an environment variable, and Azure uses managed identity, so there is no production secret at all.
