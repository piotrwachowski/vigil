namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL's limit on text, kept by the in-memory stores too so tests and the demo fail where production would: a NUL
/// character cannot be stored in <c>text</c>, and <c>jsonb</c> rejects <c>\u0000</c>. PostgreSQL answers SQLSTATE 22021
/// or 22P05; here an <see cref="ArgumentException"/>.
/// </summary>
internal static class PostgresText
{
    /// <summary>Throws when <paramref name="text"/> holds a NUL character, which a <c>text</c> column cannot store.</summary>
    public static void Check(string? text)
    {
        if (text is not null && text.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("PostgreSQL cannot store a NUL character in text (SQLSTATE 22021).", nameof(text));
        }
    }

    /// <summary>Throws when the JSON <paramref name="json"/> holds an escaped NUL, which <c>jsonb</c> rejects.</summary>
    public static void CheckJson(string? json)
    {
        if (json is not null && HasEscapedNul(json))
        {
            throw new ArgumentException("PostgreSQL's jsonb rejects \\u0000 (SQLSTATE 22P05).", nameof(json));
        }
    }

    // "\u0000" is an escape only after an odd number of backslashes ("\\u0000" is a backslash, then text).
    private static bool HasEscapedNul(string json)
    {
        for (var i = json.IndexOf("\\u0000", StringComparison.Ordinal); i >= 0; i = json.IndexOf("\\u0000", i + 1, StringComparison.Ordinal))
        {
            var backslashes = 0;
            for (var j = i; j >= 0 && json[j] == '\\'; j--)
            {
                backslashes++;
            }

            if (backslashes % 2 == 1)
            {
                return true;
            }
        }

        return false;
    }
}
