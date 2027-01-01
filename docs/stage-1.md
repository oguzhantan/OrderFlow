# Stage 1 inspection guide

Start Visual Studio from a shell initialized with `. .\local.ps1` so it inherits the connection string, or attach to the running API. Use the HTTP file from top to bottom.

1. Break in ProductsController.Create and inspect ModelState. Invalid requests can return 400 before the action through ApiController validation. Inspect Contracts.cs for price bounds and decimal rounding.
2. Break in OrderStore.PlaceAsync before SaveChangesAsync. Inspect db.ChangeTracker.DebugView.LongView and the original product Version. Step through Order.Total in OrderFlow.Domain/Entities.cs. Edit the catalog price after ordering and retrieve the same order to verify its snapshot.
3. For SQL output, set `$env:Logging__LogLevel__Microsoft__EntityFrameworkCore__Database__Command='Information'` before startup or use the Development console defaults. Look for UPDATE predicates containing Version and OUTPUT INSERTED.Version. Leave sensitive data logging disabled.
4. Debug StaleStockRollsBackEntireSave in Test Explorer. Stop after Buy and inspect both tracked versions. Enable breaking on thrown DbUpdateConcurrencyException. Continue to the assertions in a new context to see that the first stock change and extra order did not survive.
5. Run OnlyOneBuyerGetsLastUnit and ConcurrentPaymentsHaveOneWinner. Inspect the six responses. The winner returns 201. Other requests either see updated state or lose the version check and return 409. Inspect OrderFlowDb.OnModelCreating for the filtered unique index.
6. Break in Order.RecordPayment and OrderStore.RecordAsync. Send failure, inspect GET payments and PendingPayment, then send success twice. Expect two persisted attempts, Paid and a final 409. A failed attempt also updates the order version to serialize competing attempts. Debug InvalidPaymentRollsBackPaidStatus to see the amount constraint undo the status update.
7. Follow [the performance procedure](../perf/README.md). Compare P95 and P99 alongside throughput and error rate under the same conditions. A short local run is useful for regression investigation, not a capacity estimate.
