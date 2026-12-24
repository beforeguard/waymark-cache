namespace Waymark.Cache;

internal static class CacheKey
{
    public static void Validate(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!IsWellFormedUnicode(key))
        {
            throw new ArgumentException(
                "The cache key must contain well-formed Unicode text.",
                nameof(key));
        }
    }

    public static bool IsWellFormedUnicode(string key)
    {
        for (int i = 0; i < key.Length; i++)
        {
            char character = key[i];
            if (char.IsHighSurrogate(character))
            {
                if (i + 1 >= key.Length || !char.IsLowSurrogate(key[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(character))
            {
                return false;
            }
        }

        return true;
    }
}
