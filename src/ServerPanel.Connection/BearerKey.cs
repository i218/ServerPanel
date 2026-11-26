using System.Security.Cryptography;
using System.Text;

namespace ServerPanel.Connection;

public sealed class BearerKey
{
    private readonly byte[] _hash;
    public BearerKey(string token)
    {
        if (token.Length is < 43 or > 512 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("A key must contain 43–512 base64url characters.");
        _hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }
    public bool Authorizes(string authorization) => authorization.Length <= 520 &&
        authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
        CryptographicOperations.FixedTimeEquals(_hash, SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..])));
}
