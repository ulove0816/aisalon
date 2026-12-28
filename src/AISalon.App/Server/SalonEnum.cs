namespace AISalon.App.Server;

internal static class SalonEnum
{
    public static T? ParseOptional<T>(string? value, string field) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        var names = string.Join("、", Enum.GetNames<T>().Select(name => name.ToLowerInvariant()));
        throw new ArgumentException($"{field} 必须是 {names} 之一。");
    }

    public static T Parse<T>(string? value, string field, T fallback) where T : struct, Enum =>
        ParseOptional<T>(value, field) ?? fallback;
}
