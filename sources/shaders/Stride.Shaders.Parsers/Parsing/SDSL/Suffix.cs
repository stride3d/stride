namespace Stride.Shaders.Parsing.SDSL;

public record struct Suffix(int Size, bool IsFloatingPoint, bool Signed)
{
    public readonly override string ToString()
    {
        return (IsFloatingPoint, Signed, Size) switch
        {
            // More specific suffixes
            (true, _, 16) => "h",
            (true, _, 32) => "f",
            (true, _, 64) => "d",
            (false, false, 32) => "u",
            (false, true, 32) => "",
            (false, false, 64) => "ull",
            (false, true, 64) => "ll",

            (true, _, _) => $"f{Size}",
            (false, false, _) => $"u{Size}",
            (false, true, _) => $"i{Size}",
        };
    }
}
