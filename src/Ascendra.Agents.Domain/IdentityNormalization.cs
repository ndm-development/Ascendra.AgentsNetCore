using System.Globalization;
using System.Text;

namespace Ascendra.Agents.Domain;

public static class IdentityNormalization
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }
        return string.Join(' ', builder.ToString().Normalize(NormalizationForm.FormC)
            .Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static string AgentId(string? value)
    {
        var cleaned = (value ?? string.Empty).Trim();
        // Algunas exportaciones históricas expresan un dato ausente como el
        // texto literal "NULL". No es un identificador de agente y no debe
        // impedir que una promesa conserve el nombre con el que fue capturada.
        if (cleaned.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return cleaned.EndsWith(".0", StringComparison.Ordinal)
            && decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? decimal.Truncate(number).ToString(CultureInfo.InvariantCulture)
            : cleaned;
    }

}
