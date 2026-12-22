namespace Ascendra.Agents.Domain;

public interface IClientPhone
{
    string ClientId { get; }
    string Phone { get; }
    string ReferenceName { get; }
    string Relationship { get; }
    string Source { get; }
}

public static class ClientPhones
{
    // El procesamiento y la lectura normalizan el teléfono antes de indexarlo.
    public static T[] Unique<T>(IEnumerable<T> rows) where T : IClientPhone
    {
        var byPair = new Dictionary<(string Client, string Phone), T>();
        foreach (var row in rows)
        {
            var key = (row.ClientId.Trim().ToUpperInvariant(), row.Phone);
            if (!byPair.TryGetValue(key, out var existing) || Priority(row) > Priority(existing))
                byPair[key] = row;
        }
        return byPair.Values.ToArray();
    }

    // Conserva una fila real, sin combinar nombres y parentescos de personas distintas.
    private static int Priority(IClientPhone row) =>
        (string.IsNullOrWhiteSpace(row.ReferenceName) ? 0 : 4)
        + (string.IsNullOrWhiteSpace(row.Relationship) ? 0 : 2)
        + (row.Source.StartsWith("Referencia", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
}
