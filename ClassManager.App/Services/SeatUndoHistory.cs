using ClassManager.App.Models;

namespace ClassManager.App.Services;

/// <summary>有界的会话内排座快照，包含讲台侧位和完整版式；不改变排座算法。</summary>
public sealed class SeatUndoHistory(int capacity = 20)
{
    private readonly List<Snapshot> _items = new();
    public bool CanUndo => _items.Count > 0;
    public string LastAction => _items.LastOrDefault()?.Action ?? string.Empty;
    public Snapshot Capture(SeatLayout layout, string action) => new(action, layout.Rows, layout.Cols, layout.ShowHeaders,
        layout.ColumnGaps.ToArray(), layout.RowGaps.ToArray(), layout.Seats.ToDictionary(p => p.Key, p => p.Value));

    public void RecordIfChanged(Snapshot before, SeatLayout layout)
    {
        if (before.Rows == layout.Rows && before.Cols == layout.Cols && before.Headers == layout.ShowHeaders
            && before.ColumnGaps.SequenceEqual(layout.ColumnGaps) && before.RowGaps.SequenceEqual(layout.RowGaps)
            && before.Seats.Count == layout.Seats.Count && before.Seats.All(p => layout.Get(p.Key.Row, p.Key.Col) == p.Value)) return;
        _items.Add(before);
        if (_items.Count > Math.Max(1, capacity)) _items.RemoveAt(0);
    }

    public string? Undo(SeatLayout layout)
    {
        if (_items.Count == 0) return null;
        var last = _items[^1]; _items.RemoveAt(_items.Count - 1);
        layout.Resize(last.Rows, last.Cols);
        layout.ShowHeaders = last.Headers;
        for (var i = 0; i < last.ColumnGaps.Length; i++) layout.SetColumnGap(i, last.ColumnGaps[i]);
        for (var i = 0; i < last.RowGaps.Length; i++) layout.SetRowGap(i, last.RowGaps[i]);
        layout.ClearAll();
        foreach (var seat in last.Seats) layout.Set(seat.Key.Row, seat.Key.Col, seat.Value);
        return last.Action;
    }

    public void Clear() => _items.Clear();
    public sealed record Snapshot(string Action, int Rows, int Cols, bool Headers, double[] ColumnGaps,
        double[] RowGaps, Dictionary<(int Row, int Col), string> Seats);
}
