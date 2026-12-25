using System.Buffers;
using System.Text;

namespace Vigiloom.Contracts.Agent.Integrity;

/// <summary>Canonical, typed observation identity. It is not an operating-system path.</summary>
public static class IntegrityKey
{
    public static string Create(IntegrityItemKind kind, IReadOnlyList<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        string prefix = Prefix(kind);
        if (components.Count == 0 && kind is IntegrityItemKind.File or IntegrityItemKind.RegistryValue)
            throw new ArgumentException("This item requires a name.", nameof(components));
        string[]? parts = new string[components.Count + 1];
        parts[0] = prefix;
        for (int index = 0; index < components.Count; index++)
        {
            string? component = components[index];
            if (component is null || component is "." or ".." || TextValidation.ContainsControl(component) || !WellFormed(component) ||
                component.Length == 0 && (kind != IntegrityItemKind.RegistryValue || index != components.Count - 1))
                throw new ArgumentException("Invalid integrity key component.", nameof(components));
            parts[index + 1] = "+" + Uri.EscapeDataString(component);
        }
        string key = string.Join('/', parts);
        return key.Length <= 2048 ? key : throw new ArgumentException("Integrity key exceeds its limit.", nameof(components));
    }

    public static bool IsValid(IntegrityItemKind kind, string? key)
    {
        if (!Enum.IsDefined(kind) || string.IsNullOrEmpty(key) || key.Length > 2048) return false;
        int separator = key.IndexOf('/');
        if (separator < 0) return kind is IntegrityItemKind.Directory or IntegrityItemKind.RegistryKey && key == Prefix(kind);
        if (!key.AsSpan(0, separator).SequenceEqual(Prefix(kind))) return false;
        ReadOnlySpan<char> components = key.AsSpan(separator + 1);
        foreach (Range range in components.Split('/'))
        {
            ReadOnlySpan<char> part = components[range];
            if (part.IsEmpty || part[0] != '+') return false;
            ReadOnlySpan<char> encoded = part[1..];
            if (encoded.IsEmpty && (kind != IntegrityItemKind.RegistryValue || range.End.Value != components.Length)) return false;
            try
            {
                string decoded = Uri.UnescapeDataString(encoded);
                if (decoded is "." or ".." || TextValidation.ContainsControl(decoded) || !WellFormed(decoded) ||
                    !encoded.SequenceEqual(Uri.EscapeDataString(decoded))) return false;
            }
            catch (UriFormatException) { return false; }
        }
        return true;
    }

    private static bool WellFormed(string value)
    {
        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    private static string Prefix(IntegrityItemKind kind) => kind switch
    {
        IntegrityItemKind.File => "f", IntegrityItemKind.Directory => "d",
        IntegrityItemKind.RegistryKey => "k", IntegrityItemKind.RegistryValue => "v",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
