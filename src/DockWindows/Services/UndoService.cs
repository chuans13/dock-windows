using DockWindows.Models;

namespace DockWindows.Services;

public sealed record UndoEntry(string Description, CatalogData Snapshot);

public sealed class UndoService
{
    private readonly int _maxDepth;
    private readonly Stack<UndoEntry> _stack = new();

    public UndoService(int maxDepth = 20)
    {
        _maxDepth = Math.Max(1, maxDepth);
    }

    public bool CanUndo => _stack.Count > 0;
    public int Count => _stack.Count;
    public string? LastDescription => _stack.Count > 0 ? _stack.Peek().Description : null;

    public void PushSnapshot(string description, CatalogData currentState)
    {
        if (_stack.Count >= _maxDepth)
        {
            var items = _stack.Take(_maxDepth - 1).Reverse().ToList();
            _stack.Clear();
            foreach (var item in items)
            {
                _stack.Push(item);
            }
        }
        _stack.Push(new UndoEntry(description, currentState.Clone()));
    }

    public UndoEntry? Pop()
    {
        return _stack.Count > 0 ? _stack.Pop() : null;
    }

    public void Clear() => _stack.Clear();
}
