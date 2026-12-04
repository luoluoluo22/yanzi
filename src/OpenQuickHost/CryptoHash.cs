using System.Security.Cryptography;
using System.Text;

namespace OpenQuickHost;

public static class CryptoHash
{
    public static string Sha256Hex(string input) =>
        Sha256Hex(Encoding.UTF8.GetBytes(input));

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}