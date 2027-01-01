namespace OrderFlow.Domain;

public sealed class InvalidInputException(string message) : Exception(message);
public sealed class ConflictException(string message) : Exception(message);
public sealed class MissingProductException(int id) : Exception($"Product {id} was not found.");

public class Product
{
    private Product() { }

    public Product(string name, decimal price, int stockQuantity, bool isActive)
        => SetDetails(name, price, stockQuantity, isActive);

    public int Id { get; private set; }
    public string Name { get; private set; } = "";
    public decimal Price { get; private set; }
    public int StockQuantity { get; private set; }
    public bool IsActive { get; private set; }
    public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;
    public byte[] Version { get; private set; } = [];

    public void Update(string name, decimal price, int stockQuantity, bool isActive, byte[] version)
    {
        if (!Version.SequenceEqual(version))
            throw new ConflictException("Product changed. Reload before updating.");
        SetDetails(name, price, stockQuantity, isActive);
    }

    private void SetDetails(string name, decimal price, int stockQuantity, bool isActive)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 150 ||
            price is < 0.01m or > 999999999.99m || decimal.Round(price, 2) != price || stockQuantity < 0)
            throw new InvalidInputException("Invalid product details.");

        Name = name.Trim();
        Price = price;
        StockQuantity = stockQuantity;
        IsActive = isActive;
    }

    internal void Restore(int quantity)
    {
        if (StockQuantity > int.MaxValue - quantity)
            throw new ConflictException("Stock capacity exceeded.");
        StockQuantity += quantity;
    }

    internal void Reserve(int quantity) => StockQuantity -= quantity;
}

public enum OrderStatus { PendingPayment, Paid, Cancelled }

public class Order
{
    private readonly List<OrderItem> _items = [];
    private Order() { }

    public int Id { get; private set; }
    public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;
    public OrderStatus Status { get; private set; }
    public Guid? PendingPaymentKey { get; private set; }
    public DateTime? ReconcileAt { get; private set; }
    public bool PaymentQueued { get; private set; }
    public Guid? LastDeclinedKey { get; private set; }
    public string? PendingScenario { get; private set; }
    public IReadOnlyCollection<OrderItem> Items => _items.AsReadOnly();
    public decimal Total => _items.Sum(i => i.UnitPrice * i.Quantity);
    public byte[] Version { get; private set; } = [];

    public static Order Place(IReadOnlyList<(int ProductId, int Quantity)> lines,
        IReadOnlyDictionary<int, Product> inventory)
    {
        if (lines.Count is < 1 or > 100 || lines.Any(l => l.Quantity <= 0))
            throw new InvalidInputException("Specify 1 to 100 lines with positive quantities.");
        if (lines.DistinctBy(l => l.ProductId).Count() != lines.Count)
            throw new InvalidInputException("Each item must specify a distinct product.");

        // Validate the whole reservation before mutating any tracked stock.
        var order = new Order();
        var selected = new HashSet<Product>();
        foreach (var (id, quantity) in lines)
        {
            if (!inventory.TryGetValue(id, out var product))
                throw new MissingProductException(id);
            if (!selected.Add(product) || (product.Id != 0 && product.Id != id))
                throw new InvalidOperationException("Inventory must be keyed by product ID.");
            if (!product.IsActive || quantity > product.StockQuantity)
                throw new ConflictException($"Product {id} is inactive or has insufficient stock.");
            order._items.Add(new OrderItem(id, quantity, product.Price));
        }

        foreach (var item in order._items)
            inventory[item.ProductId].Reserve(item.Quantity);
        return order;
    }

    public void Cancel(IReadOnlyDictionary<int, Product> inventory)
    {
        if (Status == OrderStatus.Cancelled) return;
        if (Status != OrderStatus.PendingPayment || PendingPaymentKey != null)
            throw new ConflictException("Cannot cancel a paid or unresolved order.");
        if (_items.Count == 0) throw new InvalidOperationException("Load items before cancellation.");
        foreach (var line in _items) inventory[line.ProductId].Restore(line.Quantity);
        Status = OrderStatus.Cancelled;
    }

    public void MarkQueued()
    {
        if (PendingPaymentKey == null) throw new InvalidOperationException();
        PaymentQueued = true;
    }

    public Guid BeginPayment(string scenario)
    {
        if (Status == OrderStatus.Cancelled) throw new ConflictException("Order cancelled.");
        if (Status == OrderStatus.Paid)
            throw new ConflictException("Order already paid.");
        if (_items.Count == 0)
            throw new InvalidOperationException("Load order items before recording payment.");
        if (PendingPaymentKey is Guid key)
        {
            if (PendingScenario != scenario)
                throw new ConflictException("Payment unresolved. Retry the original outcome.");
            return key;
        }

        ReconcileAt = DateTime.UtcNow.AddSeconds(60);
        PendingScenario = scenario;
        PendingPaymentKey = Guid.NewGuid();
        return PendingPaymentKey.Value;
    }

    public void RecordPayment(Guid key, bool successful)
    {
        if (PendingPaymentKey != key || Status == OrderStatus.Paid)
            throw new ConflictException("Payment does not match the pending attempt.");
        if (!successful) LastDeclinedKey = key;
        ReconcileAt = null;
        PaymentQueued = false;
        PendingPaymentKey = null;
        PendingScenario = null;
        if (successful) Status = OrderStatus.Paid;
    }
}

public class OrderItem
{
    internal OrderItem(int productId, int quantity, decimal unitPrice)
        => (ProductId, Quantity, UnitPrice) = (productId, quantity, unitPrice);

    public int OrderId { get; private set; }
    public int ProductId { get; private set; }
    public int Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
}
