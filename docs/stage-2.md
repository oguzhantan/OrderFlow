# Stage 2 architecture

One API process and one SQL Server database. The four production projects compile separately. The existing test project exercises the HTTP and SQL boundaries and runs pure domain tests.

## Before

```mermaid
flowchart LR
    Controllers --> Entities
    Controllers --> DbContext --> SQL[(SQL Server)]
```

Controllers performed validation, inventory mutations, payment transitions, EF queries and SQL exception handling.

## Now

Arrows show source dependencies. Program is the composition root inside the API.

```mermaid
flowchart LR
    API[API controllers] --> App[Application services and store interfaces]
    Program --> App
    Program --> Infra[Infrastructure]
    Infra --> App
    App --> Domain
    API -->|DTO mapping| Domain
    Infra --> Domain
    Infra --> EF[EF Core SQL Server]
```

| Project | Inspect | Responsibility |
|---|---|---|
| OrderFlow.Api | Controllers, Contracts, BusinessErrorFilter, Program | HTTP validation, DTO mapping, ProblemDetails, DI |
| OrderFlow.Application | ProductService, OrderService | Coordinate use cases and define product and order persistence contracts |
| OrderFlow.Domain | Entities | Validate products, reserve stock, capture prices, control payment state |
| OrderFlow.Infrastructure | Stores, Registration, OrderFlowDb, Migrations | Adapt EF Core and SQL Server to the application contracts |
| OrderFlow.Tests | WorkflowTests, OrderTests | Check HTTP, transaction and domain behavior |

## Decisions and checks

- Single responsibility separates transport, coordination, rules and persistence. Interface segregation keeps product edits separate from ordering. Dependency inversion allows the application to use its own interfaces without referencing EF. Concrete services need no matching interfaces.
- The Order.Place factory checks every line before changing stock. A rejected order leaves earlier tracked products untouched. ProductStore and OrderStore are adapters. A single deterministic payment simulation needs neither interchangeable strategies nor decorators.
- Each write uses one scoped context and one SaveChangesAsync. Inventory reads and order insertion must share that context. Both successful and failed payments update the order version. The database enforces one successful attempt with a filtered unique index. The API maps known conflicts to 409 and leaves unexpected errors to the exception handler.
- Inspect OrderService.PlaceAsync → Order.Place → OrderStore.PlaceAsync and OrderService.PayAsync → Order.RecordPayment → OrderStore.RecordAsync. Use the [debugging guide](stage-1.md) for rollback and contention.
- The initial migration ID and schema remain unchanged. EF commands now target Infrastructure and use the API startup project. See [local setup](../README.md). To check the model after a build, run the following in an initialized shell.

```powershell
dotnet ef migrations has-pending-model-changes --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api
dotnet test --filter FullyQualifiedName~OrderFlow.Tests.OrderTests
```

The second command runs domain tests without SQL. Run the complete suite with SQL before shipping changes. In particular, a replacement persistence adapter must preserve atomic saves and optimistic concurrency.
