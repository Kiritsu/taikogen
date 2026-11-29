using Microsoft.AspNetCore.Identity;

namespace TaikoMapper.Web.Access;

/// <summary>
/// The site's one shared password (it is for friends), from <c>Access:PasswordHash</c> — made by
/// <c>dotnet TaikoMapper.Web.dll hash-password</c>, so the password itself never sits on the server — or
/// <c>Access:Password</c>. Stored as a salted PBKDF2 hash (ASP.NET Core Identity's <see cref="PasswordHasher{TUser}"/>).
/// Without either, the site is open in Development (local testing) and closed everywhere else.
/// </summary>
public sealed class AccessPassword
{
    public const int MinimumLength = 10;
    public const string Scheme = "TaikoAccess";

    private static readonly PasswordHasher<object> Hasher = new();
    private static readonly object User = new();
    private readonly string? _hash;

    public AccessPassword(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var hash = configuration["Access:PasswordHash"];
        var password = configuration["Access:Password"];
        if (!string.IsNullOrEmpty(hash))
        {
            if (!LooksLikeHash(hash))
                throw new InvalidOperationException("Access:PasswordHash is not a hash made by `TaikoMapper.Web hash-password`.");
            _hash = hash;
        }
        else if (!string.IsNullOrEmpty(password))
        {
            if (password.Length < MinimumLength)
                throw new InvalidOperationException($"Access:Password needs at least {MinimumLength} characters.");
            _hash = Hash(password);
        }

        IsOpen = _hash is null && environment.IsDevelopment();
    }

    /// <summary>A password is set: visitors sign in with it.</summary>
    public bool IsConfigured => _hash is not null;

    /// <summary>No password, in Development: anyone may use the site.</summary>
    public bool IsOpen { get; }

    public static string Hash(string password) => Hasher.HashPassword(User, password);

    public bool Verify(string password) =>
        _hash is not null && Hasher.VerifyHashedPassword(User, _hash, password) != PasswordVerificationResult.Failed;

    private static bool LooksLikeHash(string hash)
    {
        var bytes = new byte[hash.Length];
        return Convert.TryFromBase64String(hash, bytes, out var length) && length >= 13 + 16 + 32 && bytes[0] == 0x01;
    }
}
