using System.Security.Cryptography;
using SqlVitals.Engine.Cache;

namespace SqlVitals.Engine.Tests.Cache;

/// <summary>A cache.db in a folder of its own, deleted afterwards.</summary>
internal sealed class CacheTestFiles : IDisposable
{
    public CacheTestFiles()
    {
        Folder = Path.Combine(Path.GetTempPath(), "SqlVitalsCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
    }

    public string Folder { get; }

    public string CachePath => Path.Combine(Folder, "cache.db");

    public List<string> Log { get; } = [];

    public ResultCacheStore Store(IPayloadProtector? protector = null, TimeProvider? time = null) =>
        new(CachePath, protector ?? new XorProtector(), time, (message, _) => { lock (Log) Log.Add(message); });

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); } catch (IOException) { /* a test still had it open */ }
    }
}

/// <summary>
/// Stands in for DPAPI where a test is about something else: reversible, keyed, and failing as
/// DPAPI does for another key. The DPAPI tests themselves use <see cref="UserPayloadProtector"/>.
/// </summary>
internal sealed class XorProtector(byte key = 0x5A) : IPayloadProtector
{
    // The key is the first byte, so a payload made with another key is refused, as DPAPI refuses another user's.
    public byte[] Protect(byte[] plain) => [key, .. plain.Select(b => (byte)(b ^ key))];

    public byte[] Unprotect(byte[] encrypted) =>
        encrypted.Length > 0 && encrypted[0] == key
            ? encrypted.Skip(1).Select(b => (byte)(b ^ key)).ToArray()
            : throw new CryptographicException("Key not valid for use in specified state.");
}

/// <summary>A protector that can't decrypt anything: a copy of the file read by another Windows user.</summary>
internal sealed class OtherUserProtector : IPayloadProtector
{
    public byte[] Protect(byte[] plain) => throw new CryptographicException("Not this user's.");

    public byte[] Unprotect(byte[] encrypted) => throw new CryptographicException("Key not valid for use in specified state.");
}
