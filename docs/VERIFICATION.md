# Verification status

What has been run, and what has not. Update this file when something changes.

| Check | Status | Command |
|---|---|---|
| Solution builds (Release, 0 warnings) | Passed | `dotnet build IPLStore.sln -c Release` |
| Unit tests (61) | Passed | `dotnet test tests/IPLStore.UnitTests` |
| API tests (16) | Passed | `dotnet test tests/IPLStore.Api.Tests` |
| **Cosmos DB integration tests (5)** | **Passed** against the Cosmos DB Linux emulator (classic image, 2.14.28) with SDK 3.54.0: last-unit race has one winner, stale ETag fails the whole batch, duplicate checkout detected, continuation tokens page all items, order date filter | see README §2 |
| **Walkthrough on Cosmos DB** | **Passed**: every step of the brief's example over HTTP against the emulator (totals, concurrent checkout, retry, stale edit 412, price snapshot, date filter, audit) | API with `Storage:Provider=Cosmos` |
| Concurrency tests detect bugs | Passed: disabling the ETag check made 3 tests fail | (manual mutation, reverted) |
| Frontend tests (27, incl. axe) | Passed | `cd frontend/ipl-store-ui && npm test` |
| Frontend type check + build | Passed | `npm run build` |
| **Docker Compose on the Cosmos DB emulator (default)** | **Passed**: emulator → API (healthy, readiness includes a Cosmos round trip) → web on :8080; full walkthrough through the web tier; data still present after restarting the API container | `docker compose up --build` |
| Docker Compose fast mode (in-memory) | Passed: API and web only, log reports `Storage: InMemory` | `docker compose -f docker-compose.yml -f docker-compose.inmemory.yml up --build` |
| Load test: flash sale (300 buyers, 2 units) | Passed: 2 orders, stock 0, 0 unexpected responses, checkout p95 ≈ 0.3 s (in-memory store) | `loadtest/flash-sale.js` |
| Load test: browse and buy (50 shoppers) | 0 failed requests; latency targets missed on the in-memory store (list p95 424 ms, checkout p95 1.92 s); see DESIGN.md §6.3 | `loadtest/browse-and-buy.js` |
| Cosmos RU metric | Built; not yet read from a monitoring backend | `store.cosmos.request_charge` |
| CI workflow | Not yet run (needs the GitHub repository) | `.github/workflows/ci.yml` |
| Bicep | Not yet validated or deployed (no Azure CLI on the authoring machine) | `az deployment group what-if -g <rg> -f infra/main.bicep` |

## Emulator stability (local only)

The classic Linux emulator (2.14.28, evaluation build) was observed to:
- exit after several hours of running (once, while a second emulator container was also running on the machine);
- crash when restarted in place, when data persistence was enabled, and when recreated while the API kept calling it.

A fresh start (`docker compose down -v`, then `docker compose up -d`) worked every time (6 out of 6).

With 3 partitions the compose emulator ran out of capacity (503, substatus 1007) when the integration tests created their own database next to the app's. Compose now starts the emulator with 8 partitions; the 5 integration tests then pass while the app runs on the same emulator, and the walkthrough still passes. That is the documented recovery in the README. This affects only the local emulator; Azure Cosmos DB is a managed service.

## Cosmos SDK version

The Cosmos SDK is pinned to **3.54.0**. With 3.65.0 every query fails against the emulator with
`400 Invalid value JsonText,CosmosBinary+Base64Strings+NumberArrays+UInt64 passed for enum SupportedSerializationFormats`:
newer SDKs advertise binary serialization formats this emulator version does not recognise. Point reads and batches work on both versions; queries work only on 3.54.0. Re-test before upgrading (run the Cosmos integration suite against the emulator and an Azure account).
