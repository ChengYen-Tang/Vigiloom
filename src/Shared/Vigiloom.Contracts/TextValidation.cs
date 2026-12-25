namespace Vigiloom.Contracts;

public static class TextValidation
{
    public static bool ContainsControl(ReadOnlySpan<char> text)
    {
        foreach (char character in text)
            if (char.IsControl(character)) return true;
        return false;
    }
}
