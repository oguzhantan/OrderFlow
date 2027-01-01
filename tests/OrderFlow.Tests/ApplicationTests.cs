using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrderFlow.Api;
using OrderFlow.Application;
using OrderFlow.Domain;

namespace OrderFlow.Tests;

public sealed class ApplicationTests
{
    [Fact]
    public async Task UpdatePersistsBeforeEvictionAndStaleWriteDoesNeither()
    {
        var catalog = new Catalog();
        var handler = new UpdateProductHandler(catalog, catalog);
        var update = new UpdateProduct(1, "Revised", 3, 4, true, catalog.Item.Version);
        var result = await handler.Handle(update, default);
        Assert.Equal("Revised", result!.Name);
        Assert.Equal(new[] { "save", "evict" }, catalog.Actions);
        await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(update with { Version = new byte[8] }, default));
        Assert.Equal(2, catalog.Actions.Count);
    }

    [Fact]
    public async Task ByIdUsesCachedSnapshotWhileListReadsStore()
    {
        var catalog = new Catalog();
        var query = new GetProductHandler(catalog, catalog);
        var snapshot = await query.Handle(new GetProduct(1), default);
        Assert.Same(snapshot, await query.Handle(new GetProduct(1), default));
        Assert.Equal(1, catalog.Reads);
        var list = await new ListProductsHandler(catalog).Handle(new ListProducts(), default);
        Assert.Same(catalog.Item, Assert.Single(list));
    }

    [Fact]
    public void ValidatorsRejectMalformedInputsBeforeBusinessDecisions()
    {
        Assert.False(new GetOrderValidator().Validate(new GetOrder(0)).IsValid);
        Assert.False(new PlaceOrderValidator().Validate(new PlaceOrder([null])).IsValid);
        Assert.False(new PlaceOrderValidator().Validate(new PlaceOrder([new(1, -1)])).IsValid);
        Assert.False(new QueuePaymentValidator().Validate(new QueuePayment(1, "success!")).IsValid);
        Assert.False(new PayOrderValidator().Validate(new PayOrder(1, "SUCCESS")).IsValid);
        var edit = new UpdateProduct(7, "Pen", 2, 0, true, new byte[8]);
        var validator = new UpdateProductValidator();
        Assert.True(validator.Validate(edit).IsValid);
        Assert.False(validator.Validate(edit with { Version = null }).IsValid);
        Assert.Contains(validator.Validate(edit with { Price = 1.001m }).Errors, x => x.PropertyName == "Price");
    }

    [Fact]
    public async Task PipelineShortCircuitsInvalidRequestsWithoutLoggingInput()
    {
        var catalog = new Catalog();
        var services = new ServiceCollection();
        var logs = new Recorder();
        services.AddLogging(b => b.AddProvider(logs));
        services.AddUseCases();
        services.AddSingleton<IProductStore>(catalog);
        services.AddSingleton<IProductCache>(catalog);
        await using var provider = services.BuildServiceProvider();
        var sender = provider.GetRequiredService<ISender>();
        var command = new CreateProduct("sensitive-value", 0, 1, true);
        await Assert.ThrowsAsync<ValidationException>(() => sender.Send(command));
        Assert.Empty(catalog.Actions);
        await sender.Send(command with { Price = 2 });
        Assert.Equal(new[] { "insert", "evict" }, catalog.Actions);
        Assert.Equal(2, logs.Messages.Count(m => m.Contains("Handling CreateProduct")));
        Assert.Equal(2, logs.Messages.Count(m => m.Contains("CreateProduct elapsed")));
        Assert.DoesNotContain(logs.Messages, m => m.Contains(command.Name));
    }

    [Fact]
    public async Task PipelinePropagatesCancellationToHandler()
    {
        using var source = new CancellationTokenSource();
        var behavior = new ValidationBehavior<ListOrders, List<Order>>([]);
        await behavior.Handle(new ListOrders(), token =>
        {
            Assert.Equal(source.Token, token);
            return Task.FromResult(new List<Order>());
        }, source.Token);
    }

    [Fact]
    public void MappingPreservesVersionAndLineValues()
    {
        var version = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var cached = new ProductSnapshot(4, "Pen", 2, 8, true, DateTime.UtcNow, Convert.ToBase64String(version));
        var dto = ProductResponse.From(cached);
        Assert.Equal(version, dto.Version);
        var edit = new ProductRequest(dto.Name, dto.Price, dto.StockQuantity, dto.IsActive, dto.Version).ToUpdate(dto.Id);
        Assert.Equal(4, edit.Id);
        Assert.Equal(version, edit.Version);
        Assert.Equal(new OrderLine(4, 3), Assert.Single(new OrderRequest([new(4, 3)]).ToCommand().Items));
    }

    private sealed class Catalog : IProductStore, IProductCache
    {
        private ProductSnapshot? cached;
        public Product Item { get; } = new("Original", 1, 1, true);
        public List<string> Actions { get; } = [];
        public int Reads { get; private set; }
        public Task<List<Product>> ListAsync(CancellationToken ct) => Task.FromResult(new List<Product> { Item });
        public Task<Product?> FindAsync(int id, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<Product?>(Item);
        }
        public Task AddAsync(Product product, CancellationToken ct) => Record("insert");
        public Task SaveUpdateAsync(CancellationToken ct) => Record("save");
        public Task InvalidateAsync(int id)
        {
            cached = null;
            return Record("evict");
        }
        public async Task<ProductSnapshot?> GetAsync(int id, Func<CancellationToken, Task<ProductSnapshot?>> load,
            CancellationToken ct) => cached ??= await load(ct);

        private Task Record(string action)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> format) => Messages.Add(format(state, exception));
        public void Dispose() { }
    }
}
