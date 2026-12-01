using System.Security.Cryptography;
using System.Text;

namespace Sanare.Core.Pagination.Dedupe;

public static class PageFingerprint
{
    /// <summary>SHA-256 over the page's ordered item keys, or <see langword="null"/> when the page has none to hash.</summary>
    public static string? Compute(IReadOnlyList<string> orderedKeys)
    {
        ArgumentNullException.ThrowIfNull(orderedKeys);
        if (orderedKeys.Count == 0) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var key in orderedKeys)
        {
            var bytes = Encoding.UTF8.GetBytes(key);
            hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(bytes.Length)));
            hash.AppendData(bytes);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

