namespace Vigiloom.Contracts;

public static class TextValidation
{
    public static bool ContainsControl(ReadOnlySpan<char> text)
    {
        // Unicode Cc consists of the C0 and C1 ranges plus DEL. Span searches can vectorize longer input.
        if (text.Length >= 24)
            return text.ContainsAnyInRange('\0', '\u001F') || text.ContainsAnyInRange('\u007F', '\u009F');

        foreach (char character in text)
            if (char.IsControl(character)) return true;
        return false;
    }
}
