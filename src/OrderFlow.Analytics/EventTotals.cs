using System.Text.Json;
using OrderFlow.Streaming;

namespace OrderFlow.Analytics;

// Single local worker. The durable ID and its contribution are the same file.
public sealed class EventTotals
{
    private readonly string directory;
    private readonly Dictionary<string, int> counts = new();
    public decimal ApprovedTotal { get; private set; }
    public int Count => counts.Values.Sum();
    public int CountFor(string type) => counts.GetValueOrDefault(type);

    public EventTotals(string directory)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var data = JsonSerializer.Deserialize<BusinessEvent>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException("Unreadable analytics state.");
            Validate(data);
            Add(data);
        }
    }

    public bool Apply(BusinessEvent data)
    {
        Validate(data);
        var path = Path.Combine(directory, $"{data.EventId:N}.json");
        if (File.Exists(path))
        {
            if (JsonSerializer.Deserialize<BusinessEvent>(File.ReadAllBytes(path)) != data)
                throw new InvalidDataException("Conflicting payload for an existing event ID.");
            return false;
        }

        var temporary = path + ".tmp";
        using (var file = File.Create(temporary))
        {
            JsonSerializer.Serialize(file, data);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path);
        Add(data);
        return true;
    }

    private static void Validate(BusinessEvent data)
    {
        if (data.SchemaVersion != 1 || data.EventId == Guid.Empty || data.Timestamp == default ||
            data.OrderId <= 0 || data.Amount <= 0 || string.IsNullOrWhiteSpace(data.CorrelationId) ||
            data.EventType is not (BusinessEvent.Created or BusinessEvent.Paid or BusinessEvent.Succeeded or BusinessEvent.Failed))
            throw new InvalidDataException("Unsupported analytics event. Offset was not committed.");
    }

    private void Add(BusinessEvent data)
    {
        counts[data.EventType] = CountFor(data.EventType) + 1;
        if (data.EventType == BusinessEvent.Succeeded) ApprovedTotal += data.Amount;
    }
}
