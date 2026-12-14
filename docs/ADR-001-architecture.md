# ADR-001: Layered modular monolith with ports and adapters

**Status:** Accepted

## Context
One team builds a store with a catalogue, cart, checkout and order history. Checkout must change stock and create an order consistently. New requirements will change the backend and frontend together, so a rule must be easy to find and change in one place. Tests must cover concurrency without needing a live database on every run.

## Decision
- One ASP.NET Core API, split into four projects with inward dependencies:
  - **Domain:** entities and pure rules (`StoreRules`: quantity bounds, price validity, shipping, page size). No I/O.
  - **Application:** use-case services (`CatalogService`, `CartService`, `CheckoutService`, `OrderService`), request/response contracts, typed errors, and repository **ports** (`ICatalogRepository`, `ICartRepository`, `IOrderRepository`).
  - **Infrastructure:** adapters for the ports (Cosmos DB and an in-memory store with the same ETag/batch semantics), DI wiring, initializer, background reconciler.
  - **Api:** minimal-API endpoints that only translate HTTP to use cases, plus auth, problem details, rate limits and telemetry.
- The React app is a separate deployable with its own typed client; nginx serves it and proxies `/api` (same origin).
- Constructor injection everywhere; `TimeProvider` is injected so tests control time.

## Alternatives considered
- **Microservices (catalogue / cart / order):** independent scaling and deploys, but checkout becomes a distributed saga, with more failure modes, infrastructure and on-call load for one team. Rejected for now; the ports are the future service boundaries.
- **Single project with folders:** less ceremony, but nothing stops the HTTP layer from calling Cosmos directly. Project references enforce the dependency rule at compile time.
- **CQRS + MediatR:** read and write models are identical today; a mediator adds indirection without behaviour.
- **Generic `IRepository<T>`:** hides the operations that matter (conditional batch commit, ReadMany) behind CRUD.

## Consequences
- Business rules are tested against the in-memory adapter in milliseconds, including real races; the same contract is re-checked against Cosmos in the integration suite.
- A new requirement usually touches one service, one contract and one page.
- The in-memory store must keep matching Cosmos semantics (ETags, 409/412, atomic batches). The Cosmos integration tests guard against drift.
- Scaling is per process, not per feature. Acceptable until one area needs a different scale or release cadence.
