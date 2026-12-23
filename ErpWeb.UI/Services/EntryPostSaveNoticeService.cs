namespace ErpWeb.UI.Services;

/// <summary>
/// Circuit-scoped, one-shot flash notice store for carrying a post-save confirmation banner across
/// a redirect from <c>/new</c> (or <c>/copy</c>, <c>/revise</c>) to <c>/edit/{docNo}</c> or
/// <c>/view/{docNo}</c> without polluting URLs with query-string flags.
/// </summary>
public sealed class EntryPostSaveNoticeService
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider;
    private PendingNotice? _pending;

    public EntryPostSaveNoticeService()
        : this(TimeProvider.System)
    {
    }

    public EntryPostSaveNoticeService(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Stores a one-shot saved notice for <paramref name="targetRoute"/>, overwriting any previous
    /// unconsumed notice in this circuit.
    /// </summary>
    public void Set(string targetRoute, string message)
    {
        var normalized = NormalizePath(targetRoute);
        if (string.IsNullOrEmpty(normalized) || string.IsNullOrWhiteSpace(message))
        {
            _pending = null;
            return;
        }

        _pending = new PendingNotice(
            normalized,
            message.Trim(),
            _timeProvider.GetUtcNow() + DefaultTtl);
    }

    /// <summary>
    /// Attempts to consume a pending post-save notice matching the current app-relative location.
    /// Uses <see cref="AppNavigation.RelativePath"/> so IIS sub-application base paths (e.g. <c>/erpweb</c>)
    /// match identically to site-root deployments.
    /// </summary>
    public bool TryConsume(AppNavigation navigation, out string? message)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        return TryConsume(navigation.RelativePath, out message);
    }

    /// <summary>
    /// Attempts to consume a pending post-save notice matching <paramref name="currentRouteOrUri"/>.
    /// Consumes at most once; expired notices (past <see cref="DefaultTtl"/>) are discarded.
    /// </summary>
    public bool TryConsume(string? currentRouteOrUri, out string? message)
    {
        message = null;
        if (_pending is null)
        {
            return false;
        }

        if (_timeProvider.GetUtcNow() > _pending.ExpiresAt)
        {
            _pending = null;
            return false;
        }

        var normalized = NormalizePath(currentRouteOrUri);
        if (string.IsNullOrEmpty(normalized)
            || !string.Equals(_pending.NormalizedPath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        message = _pending.Message;
        _pending = null;
        return true;
    }

    public void Clear() => _pending = null;

    internal static string NormalizePath(string? routeOrUri)
    {
        if (string.IsNullOrWhiteSpace(routeOrUri))
        {
            return string.Empty;
        }

        var raw = routeOrUri.Trim();
        string path;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute))
        {
            path = absolute.AbsolutePath;
        }
        else
        {
            var cut = raw.IndexOfAny(['?', '#']);
            path = cut >= 0 ? raw[..cut] : raw;
        }

        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            // Keep raw path when a route contains an unescaped '%' character.
        }

        path = path.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        if (path.Length > 1)
        {
            path = path.TrimEnd('/');
        }

        return path;
    }

    private sealed record PendingNotice(string NormalizedPath, string Message, DateTimeOffset ExpiresAt);
}
