using System.Security.Cryptography;
using System.Text;
using Haa.Core.Runner;

namespace Haa.Core.EngineBridge;

/// <summary>
/// Deterministic Named Pipe addressing helpers matching HAA-engine's
/// PathHashing install-directory hash and HAA_ENGINE_&lt;hash&gt; convention.
/// </summary>
public static class EngineBridgeAddressing
{
    public const string PipeNamePrefix = "HAA_ENGINE_";

    /// <summary>
    /// Normalizes an installation root directory (full path, trimmed trailing
    /// directory separators, invariant lowercase) using the exact same rules as
    /// HAA-engine PathHashing and SingleInstanceGuard.
    /// </summary>
    public static string NormalizeInstallDirectory(string? installDirectory)
    {
        var raw = string.IsNullOrWhiteSpace(installDirectory)
            ? SingleInstanceGuard.ResolveDefaultInstallDirectory()
            : installDirectory.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var full = Path.GetFullPath(raw);
        return full
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
    }

    /// <summary>
    /// Computes the 16-character uppercase SHA-256 hex prefix of the normalized
    /// installation directory, matching HAA-engine PathHashing.ComputeInstallPathHash
    /// and SingleInstanceGuard.ComputeInstallPathHash.
    /// </summary>
    public static string ComputeInstallHash(string? installDirectory = null)
    {
        var normalized = NormalizeInstallDirectory(installDirectory);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    /// <summary>
    /// Builds the deterministic HAA_ENGINE_&lt;16-hex&gt; Named Pipe name for the given
    /// installation directory (or the current application base directory when omitted).
    /// </summary>
    public static string BuildEnginePipeName(string? installDirectory = null)
        => $"{PipeNamePrefix}{ComputeInstallHash(installDirectory)}";
}
