using System.Collections.Concurrent;
using System.Security.Cryptography;
using POS.Shared;

namespace POS.WebApp;

public sealed class PosSessionManager
{
    public const string CookieName = "pos_session";
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    public string CreateSession(UserAccount user)
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        _sessions[token] = new SessionEntry(user, DateTimeOffset.UtcNow.Add(SessionLifetime));
        return token;
    }

    public UserAccount? Validate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        if (!_sessions.TryGetValue(token, out var entry))
        {
            return null;
        }

        if (entry.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }

        return entry.User;
    }

    public void Revoke(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            _sessions.TryRemove(token, out _);
        }
    }

    private sealed record SessionEntry(UserAccount User, DateTimeOffset ExpiresAt);
}
