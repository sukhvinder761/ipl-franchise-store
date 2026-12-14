# AI usage

## Tools
- **Kiro** (AI coding assistant in the Kiro IDE; the model is selected automatically by the service), used in agent mode with access to the repository, a terminal and Docker.
- An earlier AI-assisted pass produced the first scaffold (single-container design, one `StoreService`). It did not compile in Release and had placeholder tests; it was reviewed against the brief and largely replaced.

**How I worked with it:** the AI wrote most of the code, tests, scripts and documents. I set the goals and scope, ran the application myself, reported what went wrong, questioned the design, and decided what to build and what to leave out. Nothing was accepted as done until it had been seen working.

## Where it helped

| Area | What the AI did | How it was checked |
|---|---|---|
| Gap analysis | Compared the first scaffold with the brief and listed gaps (Release build compiled nothing, tautological tests, open admin header, global rate limiter, no consistency level or observability) | Each gap reproduced, e.g. `dotnet build -c Release` built nothing, and the fixed solution then failed on missing `using`s |
| Backend | Wrote the layered rewrite: domain rules, services, Cosmos repositories (transactional batches, ETags, ReadMany, continuation tokens), in-memory store, outbox and reconciler, auth, problem details, rate limits, telemetry | 61 unit + 16 API tests; a deliberate mutation (ETag check disabled) made 3 concurrency tests fail, showing they detect overselling and lost updates |
| Frontend | Wrote the typed client, idempotent-action hook, pages, and component and accessibility tests | 27 Vitest tests including axe; type check and production build; used in the browser |
| Cosmos DB verification | Ran the integration suite and the brief's walkthrough on the emulator; diagnosed the SDK 3.65 query incompatibility and pinned 3.54.0; raised the emulator partition count when tests ran out of capacity next to the app | 5/5 integration tests and every walkthrough step on the emulator; data survived an API restart |
| Delivery | Dockerfiles, Docker Compose (emulator by default, in-memory fast mode), nginx, CI and deploy workflows, Bicep | Compose verified end to end on the emulator; CI and Bicep written but not yet run |
| Load testing | k6 flash-sale and browse-and-buy scripts, and the per-operation RU metric | Flash sale: 2 orders for 2 units out of 300 buyers; browse results recorded as measured, including missed latency targets |
| Research | Found that the Cosmos vNext emulator ignores `If-Match` inside batches, which decided the emulator image | GitHub issue linked in README |
| Documentation | Drafted README, DESIGN.md (6 Mermaid diagrams) and the ADRs from the implemented code | Figures cross-checked against the code; diagrams rendered with the Mermaid CLI |

## What was not delegated

**Problems I found by running the application myself** (each one was then fixed):
- F5 in Visual Studio failed with `Cosmos:Key is empty`. Fixed: Development defaults to the in-memory store, and a separate `cosmos-emulator` launch profile uses Cosmos.
- The debugger stopped on `OperationCanceledException` from the background reconciler at shutdown. Fixed: normal cancellation is handled.
- Builds failed because a running API process locked the DLLs. Resolved by stopping the stale process.
- Orders seemed to disappear after reopening the browser. The cause was two copies of the store running (`:8080` on Cosmos, `:5173` on an in-memory API). Documented which URL to use and why.
- The emulator's Data Explorer showed a certificate error. Documented the safe local workaround.
- The Cosmos emulator kept crashing. I approved removing a leftover emulator container that was competing for resources. The tested recovery (fresh start) is documented.

**Decisions I made:**
- **Cosmos DB must actually be used, not only coded.** I questioned that every run so far used the in-memory store. That led to verifying on the emulator, finding the SDK incompatibility, and making `docker compose up` run on Cosmos by default.
- **Nothing in the brief left missing.** I had the work checked against every requirement and every "What to Submit" item, and asked for gaps to be fixed rather than listed.
- **Scope.** After discussing the options, I chose not to build a login screen (the brief lets me choose how users are identified; the API validates real JWTs), not to add SignalR, and not to add Azure services without a requirement. Multi-tenancy stays design-only, as the brief says.
- **Azure services.** I asked why Docker Compose and Bicep were used and which Azure services this project needs, and kept only those tied to a requirement.
- **What the design must justify.** I set the questions the design has to answer: how easily the code can change, which design methodology and why, why Cosmos DB and these Azure services and not others, the path to deployment, and scalability. That led to the "why Cosmos DB" reasoning, the methodology section, the diagrams and the scalability analysis.
- **Scalability.** I asked whether it would handle 10 million users, which produced the worked capacity example and the finding that catalogue reads, not checkouts, are the first limit (DESIGN.md §6.5).
- **Seed data** for all 10 IPL franchises, keeping the brief's walkthrough results unchanged.
- **Architecture diagrams** in DESIGN.md.

**Ownership:** I take responsibility for this code as my own: being able to explain every part and change it without AI help. The parts that matter most:

- **Code paths**
  - Checkout: `CheckoutService.CheckoutAsync` → validation of every line → `CosmosCatalogRepository.CommitCheckoutAsync` (one transactional batch with `If-Match` per product) → `CompleteAsync` (order, cart clean-up) → `CheckoutReconciler` for crash recovery.
  - Cart: `CartService.MutateAsync`: idempotency record and cart written in one batch, ETag retry on concurrent edits.
  - Admin edit: `CatalogService.UpdateAsync`: `If-Match` (428 if missing, 412 if stale), audit records in the same batch.
  - Request pipeline: `Program.cs` middleware order, `Auth.cs` policies, `ErrorHandling.cs` problem details, `Middleware.cs` rate limits and correlation id.
  - Front end: `api/client.ts` (typed client, `ApiError.retryable`), `lib/useIdempotentAction.ts` (one request per intent, same key on retry), `pages/CheckoutPage.tsx` (expected total, failing lines).
- **Decisions and their alternatives**: partition keys (`/storeId` for atomic checkout vs the hot-partition cost), Session consistency, optimistic concurrency vs locks, client-generated ids, the outbox, modular monolith vs microservices, Cosmos DB vs Azure SQL, Container Apps vs App Service/AKS, managed identity instead of Key Vault, Bicep vs Terraform, and why no SignalR, Redis or Service Bus.
- **Limits, with numbers**: 10,000 RU/s and 20 GB per logical partition, 100 operations per batch (hence the 40-line cart cap), ~60 RU per checkout and ~160 checkouts/s (estimates), the 10-million-user calculation, and the order of the scaling steps.
- **What is not yet verified**: no Azure account run, CI not yet run, Bicep not yet deployed, RU figures are estimates, and the browse load test missed its latency targets on the in-memory store.

## Known AI-related risks and how they were handled
- **Plausible but unverified code:** nothing is claimed as working without a test or a manual run. What is not yet verified (Azure account run, CI, Bicep deployment) is listed in DESIGN.md §11 and docs/VERIFICATION.md.
- **Tests that pass for the wrong reason:** the concurrency tests were checked with a deliberate mutation, and the emulator image was chosen so ETag preconditions are actually enforced.
- **Secrets:** no real keys in the repository. Only the emulator's fixed, public development key appears in local configuration; Azure uses managed identity with keys disabled.
