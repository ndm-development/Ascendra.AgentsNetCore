using System.Security.Cryptography;
using System.Text;

namespace Ascendra.Agents.Domain;

public static class WithdrawnReferences
{
    // Huellas de pares normalizados. La corrección no afecta al mismo número en otros clientes.
    public const string First = "08394fe49b9f7ff892d25848516e250e2f3e41f03f5ef60cc0b2ab42bcd2fdb9";
    public const string Second = "da5d504eb94ac94bded563060728c189d6a3dd4b9ff7fb0e61ff6d4334869bdb";

    public static bool Contains(string clientId, string phone)
    {
        var bytes = Encoding.UTF8.GetBytes($"{clientId}|{phone}");
        return Convert.ToHexStringLower(SHA256.HashData(bytes)) is First or Second;
    }
}
