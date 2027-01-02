namespace Stride.Shaders.Parsing;

public struct ErrorLocation
{
    public int Position { get; private set; }
    public int Line { get; private set; }
    public int Column { get; private set; }

    public ErrorLocation(string code, int position)
    {
        var clamped = Math.Clamp(position, 0, code.Length);
        var before = code.AsSpan(0, clamped);
        Line = before.Count('\n') + 1;
        Column = clamped - before.LastIndexOf('\n');
        Position = clamped;
    }

    public override readonly string ToString()
    {
        return $"[{Line}, {Column}]";
    }
}
