using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.SharedKernel.Common;

/// <summary>
/// Resolves canonical creator identity from the authenticated server context,
/// ignoring client-supplied creator strings whenever an authenticated user exists.
/// </summary>
public static class CreatedByResolver
{
    public const string SystemFallbackName = "Hệ thống";

    public static string Resolve(ICurrentUser? currentUser, string? fallback = null)
    {
        if (currentUser is { IsAuthenticated: true })
        {
            if (!string.IsNullOrWhiteSpace(currentUser.Name))
                return currentUser.Name.Trim();

            if (!string.IsNullOrWhiteSpace(fallback))
                return fallback.Trim();

            if (!string.IsNullOrWhiteSpace(currentUser.Email))
                return currentUser.Email.Trim();

            return SystemFallbackName;
        }

        return !string.IsNullOrWhiteSpace(fallback)
            ? fallback.Trim()
            : SystemFallbackName;
    }

    public static Guid? ResolveId(ICurrentUser? currentUser) =>
        currentUser is { IsAuthenticated: true } && currentUser.Id != Guid.Empty
            ? currentUser.Id
            : null;
}
