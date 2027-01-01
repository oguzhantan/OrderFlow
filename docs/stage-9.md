# Stage 9 — Application architecture

The Order Service exposes eleven requests. Controllers bind HTTP inputs, send one request via ISender and map results to explicit response DTOs. OrderFlow.Application groups commands, queries, validators and existing ports by feature. The shared namespace keeps the infrastructure contracts stable.

| Feature | Commands | Queries |
| --- | --- | --- |
| Products | CreateProduct, UpdateProduct | GetProduct, ListProducts |
| Orders | PlaceOrder, CancelOrder | GetOrder, ListOrders |
| Payments | PayOrder, QueuePayment | ListPayments |

## Request flow

```text
MVC binding → ISender → RequestLogging → ExecutionTime → ValidationBehavior → handler
                                                                         ↓
                                                           domain + existing ports
                                                                         ↓
                                                  SQL / cache / Payment Service HTTP
```

RequestPipeline.cs registers handlers from the Application assembly and explicitly registers validators. The two parameterless list queries have no input constraints. Logging records request type, exception type and elapsed time, excluding payloads, provider keys, credentials and exception messages. Timing includes validation and uses a monotonic clock, including on failure.

MVC retains transport annotations for binding, OpenAPI and existing field errors. FluentValidation guards application requests, including direct calls via the mediator. BusinessErrorFilter preserves field-level ValidationProblemDetails, the missing-version and null-line 400 titles, and 404 for nonpositive resource IDs. Domain objects remain responsible for stock, line uniqueness, version checks, payment transitions and compensation.

## Consistency

Both sides of CQRS use the existing Order database. GetProduct reads an immutable cache snapshot. ListProducts and inventory decisions use SQL. Commands invalidate only after persistence. PlaceOrder uses the existing stock, order and Outbox transaction. CancelOrder still guards compensation with row versions.

PayOrder and QueuePayment share PaymentService with reconciliation. A reservation is persisted before HTTP. Async acceptance still commits the reservation and Outbox together. No pipeline transaction spans HTTP, broker calls or a retry. Payment Service, the two Rabbit handlers, publisher leases, Kafka offsets and reconciliation retain their Stage 8 boundaries. See [distributed consistency](stage-8.md). No schema migration or new deployment unit is needed.

## Dependency decision

- [MediatR 12.5.0](https://www.nuget.org/packages/MediatR/12.5.0) and [FluentValidation 12.1.1](https://www.nuget.org/packages/FluentValidation/12.1.1) are pinned to Apache-2.0 releases. The [license](https://www.apache.org/licenses/LICENSE-2.0) allows use without fees and includes redistribution obligations. Recheck support, advisories and terms before upgrades.
- [Mapperly 4.3.1](https://www.nuget.org/packages/Riok.Mapperly/4.3.1) also uses Apache-2.0. The small set of conversions fits explicit methods in Contracts.cs. They preserve snapshot version bytes and sorted order lines, and exclude the internal key from payment history. The async acceptance response intentionally includes its payment key.
- [MediatR 15](https://www.nuget.org/packages/MediatR/15.0.0) and [AutoMapper 17](https://www.nuget.org/packages/AutoMapper/17.0.0) use licensing with conditional free Community eligibility. The published [MediatR](https://mediatr.io/) and [AutoMapper](https://automapper.io/) criteria include annual gross revenue or registered nonprofit budget below USD 5 million, no more than USD 10 million in outside capital ever received, and government exclusions. No eligibility assumption or license key is required for the selected releases.

## Verification

Run the [README verification commands](../README.md#verification) from an Admin test shell. ApplicationTests exercises handlers, a cache double, validation, mapping and the real mediator pipeline. WorkflowTests checks public HTTP contracts. MessagingTests, StreamingTests and ConsistencyTests keep real SQL, RabbitMQ and Kafka in the regression suite.

To check the standard image build without replacing local service tags, run `docker compose -p orderflow-stage9 --profile apps build orders payments analytics`. This command only builds images.
