namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

/// <summary>RPM EVR ordering, including pre-release and post-release snapshot operators.</summary>
internal readonly record struct RpmVersion(uint Epoch, string Version, string Release) : IComparable<RpmVersion>
{
    public override string ToString() => $"{Epoch}:{Version}-{Release}";

    internal static RpmVersion? Parse(string? evr)
    {
        if (evr is not { Length: > 0 and <= 2048 }) return null;
        int colon = evr.IndexOf(':');
        int dash = evr.IndexOf('-');
        if (colon <= 0 || dash <= colon + 1 || dash == evr.Length - 1 ||
            !uint.TryParse(evr.AsSpan(0, colon), System.Globalization.NumberStyles.None, null, out uint epoch) ||
            !Valid(evr.AsSpan(colon + 1, dash - colon - 1)) || !Valid(evr.AsSpan(dash + 1))) return null;
        return new(epoch, evr[(colon + 1)..dash], evr[(dash + 1)..]);

        static bool Valid(ReadOnlySpan<char> part)
        {
            bool hasSegment = false;
            foreach (char c in part)
                if (char.IsAsciiLetterOrDigit(c)) hasSegment = true;
                else if (c is not ('.' or '_' or '+' or '~' or '^')) return false;
            return hasSegment;
        }
    }

    public int CompareTo(RpmVersion other)
    {
        int order = Epoch.CompareTo(other.Epoch);
        if (order == 0) order = Compare(Version, other.Version);
        return order != 0 ? order : Compare(Release, other.Release);
    }

    private static int Compare(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        while (true)
        {
            a = a.TrimStart("._+");
            b = b.TrimStart("._+");
            char x = a.IsEmpty ? '\0' : a[0];
            char y = b.IsEmpty ? '\0' : b[0];
            if (x == '~' || y == '~')
            {
                if (x != y) return x == '~' ? -1 : 1;
            }
            else if (a.IsEmpty || b.IsEmpty) return a.Length.CompareTo(b.Length);
            else if (x == '^' || y == '^')
            {
                if (x != y) return x == '^' ? -1 : 1;
            }
            else
            {
                bool numeric = char.IsAsciiDigit(x);
                if (numeric != char.IsAsciiDigit(y)) return numeric ? 1 : -1;
                ReadOnlySpan<char> left = Next(ref a, numeric);
                ReadOnlySpan<char> right = Next(ref b, numeric);
                if (numeric && left.Length != right.Length) return left.Length.CompareTo(right.Length);
                int order = left.SequenceCompareTo(right);
                if (order != 0) return order;
                continue;
            }
            a = a[1..];
            b = b[1..];
        }

        static ReadOnlySpan<char> Next(ref ReadOnlySpan<char> rest, bool numeric)
        {
            int n = 1;
            while (n < rest.Length && (numeric ? char.IsAsciiDigit(rest[n]) : char.IsAsciiLetter(rest[n]))) n++;
            ReadOnlySpan<char> part = rest[..n];
            rest = rest[n..];
            return numeric ? part.TrimStart('0') : part;
        }
    }
}
