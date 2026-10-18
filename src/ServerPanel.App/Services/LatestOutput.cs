using System.Collections.Concurrent;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

/// <summary>Bounded latest output, not an archival log.</summary>
public sealed class LatestOutput(IPanelStore? store)
{
    public const int Capacity = 500;
    public const int MaxTextLength = 4000;
    public const int MaxBatchSize = 100;
    private readonly ConcurrentDictionary<(string Kind, string Id), Queue<OutputLine>> _memory = new();
    private long _sequence;

    public static OutputLineRequest[] Validate(IReadOnlyList<OutputLineRequest>? lines)
    {
        if (lines is null || lines.Count is < 1 or > MaxBatchSize)
            throw new ArgumentException("Provide 1–100 output lines per batch.");
        return lines.Select(line =>
        {
            if (line is null || line.Text is null || line.Text.Length > MaxTextLength || line.Text.IndexOfAny(['\0', '\r', '\n']) >= 0)
                throw new ArgumentException("Each output record must be one line of at most 4000 characters, without NUL, CR or LF.");
            if (line.Stream is not ("stdout" or "stderr" or "log"))
                throw new ArgumentException("Output stream must be stdout, stderr, or log.");
            return line;
        }).ToArray();
    }

    public void Append(string kind, string id, IReadOnlyList<OutputLineRequest> lines)
    {
        var valid = Validate(lines);
        if (store is not null) { store.AppendOutput(kind, id, valid); return; }
        var queue = _memory.GetOrAdd((kind, id.ToUpperInvariant()), _ => new Queue<OutputLine>());
        lock (queue)
            foreach (var line in valid)
            {
                queue.Enqueue(new OutputLine(Interlocked.Increment(ref _sequence), line.Stream, line.Text, DateTimeOffset.UtcNow));
                while (queue.Count > Capacity) queue.Dequeue();
            }
    }

    public IReadOnlyList<OutputLine> Get(string kind, string id, int limit = Capacity)
    {
        if (store is not null) return store.GetOutput(kind, id, Math.Clamp(limit, 1, Capacity));
        if (!_memory.TryGetValue((kind, id.ToUpperInvariant()), out var queue)) return [];
        lock (queue) return queue.TakeLast(Math.Clamp(limit, 1, Capacity)).ToArray();
    }
}
