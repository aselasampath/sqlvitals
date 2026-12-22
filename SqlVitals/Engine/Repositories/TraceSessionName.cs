using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlVitals.Engine.Repositories;

/// <summary>
/// The name of a live SP trace's event session, which says who made it (#288):
/// <c>SqlVitals_SpTrace_1a2b3c4d_18484_6949a1c0_1</c> is the configured name, this PC, the process,
/// when that process started, and a number. No two running copies share a session, and a session left
/// behind by a copy that has gone can be told from one that is in use.
/// </summary>
internal static partial class TraceSessionName
{
    // A session's name is a sysname, 128 characters; what follows the configured name takes under 45.
    private const int MaxBaseLength = 80;

    // How far apart two reads of one process's start may be, in seconds.
    private const long StartSlack = 2;

    // This process's sessions that a trace is using, or about to create.
    private static readonly ConcurrentDictionary<string, byte> InUse = new(StringComparer.Ordinal);

    private static readonly Lazy<Owner> LazyMe = new(() =>
    {
        using var process = Process.GetCurrentProcess();
        return new Owner(MachineId(), process.Id, StartOf(process));
    });

    private static int _last;

    /// <summary>The PC and the process that made a session; <paramref name="Started"/> in Unix seconds.</summary>
    internal readonly record struct Owner(string Machine, int ProcessId, long Started);

    /// <summary>This process.</summary>
    internal static Owner Me => LazyMe.Value;

    /// <summary>A name no other trace has.</summary>
    public static string New(string baseName) => Format(baseName, Me, Interlocked.Increment(ref _last));

    internal static string Format(string baseName, Owner owner, int number) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix(baseName)}{owner.Machine}_{owner.ProcessId}_{owner.Started:x}_{number}");

    /// <summary>What every session made with this configured name starts with.</summary>
    public static string Prefix(string baseName) => (baseName.Length > MaxBaseLength ? baseName[..MaxBaseLength] : baseName) + "_";

    /// <summary>A trace of this process is using the session: it isn't a leftover.</summary>
    public static void Use(string name) => InUse[name] = 0;

    /// <summary>The trace is over, whether or not its session could be dropped.</summary>
    public static void Release(string name) => InUse.TryRemove(name, out _);

    /// <summary>
    /// A session SqlVitals made on this PC that no trace is using: its process has gone, or it is
    /// this process and its trace is over. Another PC's session is never one: whether that copy
    /// still runs can't be known from here.
    /// </summary>
    public static bool IsLeftover(string name, string baseName) => IsLeftover(name, baseName, Me, InUse.ContainsKey, IsRunning);

    internal static bool IsLeftover(string name, string baseName, Owner me, Func<string, bool> inUse, Func<Owner, bool> isRunning)
    {
        if (Parse(name, baseName) is not { } owner || owner.Machine != me.Machine)
            return false;
        return owner == me ? !inUse(name) : !isRunning(owner);
    }

    /// <summary>Who made a session; null when its name isn't one SqlVitals gives.</summary>
    internal static Owner? Parse(string name, string baseName)
    {
        var prefix = Prefix(baseName);
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var match = OwnerPattern().Match(name, prefix.Length);
        return match.Success
            && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
            && long.TryParse(match.Groups[3].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var started)
            ? new Owner(match.Groups[1].Value, processId, started)
            : null;
    }

    /// <summary>The process still runs. When that can't be told, it does: its session is left alone.</summary>
    internal static bool IsRunning(Owner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.ProcessId);
            // Windows gives a process's id to a later one.
            return Math.Abs(StartOf(process) - owner.Started) <= StartSlack;
        }
        catch (ArgumentException)
        {
            return false;   // no such process
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return true;    // another user's, or it is ending as we look
        }
    }

    private static long StartOf(Process process) => new DateTimeOffset(process.StartTime).ToUnixTimeSeconds();

    // The PC's name and Windows' own id for it, hashed: the server needn't be told either.
    private static string MachineId()
    {
        var windowsId = OperatingSystem.IsWindows()
            ? Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string
            : null;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.MachineName}|{windowsId}")))[..8];
    }

    [GeneratedRegex(@"\G([0-9a-f]{8})_([0-9]{1,10})_([0-9a-f]{1,12})_[0-9]{1,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerPattern();
}
