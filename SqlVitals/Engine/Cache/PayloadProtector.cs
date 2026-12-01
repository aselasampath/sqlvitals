using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SqlVitals.Engine.Cache;

/// <summary>Encrypts a cached payload before it is written to <c>cache.db</c>, and decrypts it when read (#257).</summary>
public interface IPayloadProtector
{
    byte[] Protect(byte[] plain);

    /// <summary>Throws <see cref="CryptographicException"/> for a payload it can't decrypt: another user's, or other entropy's.</summary>
    byte[] Unprotect(byte[] encrypted);
}

/// <summary>
/// DPAPI for the current Windows user (#257), with SqlVitals' own entropy: only the same Windows
/// user on the same PC can decrypt a payload, and another program's DPAPI blob doesn't decrypt as
/// one of ours. A process running as that user can still call DPAPI itself; see docs/Security-and-Privacy.md.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UserPayloadProtector(string entropy = UserPayloadProtector.DefaultEntropy) : IPayloadProtector
{
    /// <summary>Raised only if the payload's encryption itself changes: every older entry is then a miss.</summary>
    public const string DefaultEntropy = "SqlVitals.Cache.v1";

    private readonly byte[] _entropy = Encoding.UTF8.GetBytes(entropy);

    public byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, _entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] encrypted) => ProtectedData.Unprotect(encrypted, _entropy, DataProtectionScope.CurrentUser);
}
