namespace Takestead.Core.Editing;

public sealed class EditHistory(Edit first)
{
    private readonly Stack<Edit> _before = [], _after = [];
    private string? _kind;

    public Edit Current { get; private set; } = first;
    public bool CanUndo => _before.Count > 0;
    public bool CanRedo => _after.Count > 0;

    /// <param name="kind">Changes of the same kind right after each other are undone together, such as pulling at a slider.</param>
    public void Change(Edit next, string? kind = null)
    {
        if (ReferenceEquals(next, Current)) return;
        if (kind is null || kind != _kind) _before.Push(Current);
        _kind = kind;
        _after.Clear();
        Current = next;
    }

    /// <summary>The next change is undone by itself, whatever its kind.</summary>
    public void Close() => _kind = null;

    public void Undo() => Step(_before, _after);
    public void Redo() => Step(_after, _before);

    private void Step(Stack<Edit> from, Stack<Edit> to)
    {
        if (from.Count == 0) return;
        to.Push(Current);
        Current = from.Pop();
        _kind = null;
    }
}
