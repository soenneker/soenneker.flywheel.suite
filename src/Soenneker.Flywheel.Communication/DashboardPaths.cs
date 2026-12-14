namespace Soenneker.Flywheel.Communication;

/// <summary>Validates and combines dashboard and engine route prefixes.</summary>
public static class DashboardPaths
{
    /// <summary>Normalizes an absolute route prefix. Use / for no prefix; nested prefixes are supported.</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("A Flywheel path must start with a single slash.", nameof(path));
        string normalized = path.TrimEnd('/');
        if (normalized.Length == 0) return "/";
        for (int i = 1; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c == '/' ? normalized[i - 1] == '/' : !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                throw new ArgumentException("Flywheel path segments must contain only ASCII letters, digits, hyphens, or underscores.", nameof(path));
        }
        return normalized;
    }

    /// <summary>Returns a relative endpoint path that preserves the configured backend address's application base.</summary>
    public static string Relative(string prefix, string endpoint)
    {
        string left = prefix.Trim('/');
        string right = endpoint.Trim('/');
        return left.Length == 0 ? right : right.Length == 0 ? left : string.Concat(left, "/", right);
    }
}
