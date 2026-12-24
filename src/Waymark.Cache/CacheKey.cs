using System.Text;

namespace Waymark.Cache;

internal static class CacheKey
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static int Validate(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        bool containsNonWhitespace = false;
        int byteCount = 0;
        for (int index = 0; index < key.Length;)
        {
            Rune rune;
            char character = key[index];
            if (char.IsHighSurrogate(character))
            {
                if (index + 1 >= key.Length || !char.IsLowSurrogate(key[index + 1]))
                {
                    throw InvalidUnicode();
                }

                rune = new Rune(char.ConvertToUtf32(character, key[index + 1]));
                index += 2;
            }
            else if (char.IsLowSurrogate(character))
            {
                throw InvalidUnicode();
            }
            else
            {
                rune = new Rune(character);
                index++;
            }

            containsNonWhitespace |= !Rune.IsWhiteSpace(rune);
            if (IsDisallowed(Rune.GetUnicodeCategory(rune)))
            {
                throw InvalidCharacter();
            }

            byteCount += rune.Utf8SequenceLength;
            if (byteCount > InMemoryKeyValueCache.MaxKeyLengthBytes)
            {
                throw InvalidLength();
            }
        }

        if (!containsNonWhitespace)
        {
            throw new ArgumentException(
                "The cache key must contain at least one non-whitespace character.",
                nameof(key));
        }

        return byteCount;
    }

    public static byte[] Encode(string key) => StrictUtf8.GetBytes(key);

    public static string Decode(byte[] bytes) => StrictUtf8.GetString(bytes);

    private static ArgumentException InvalidCharacter() => new(
        "The cache key cannot contain control, line/paragraph separator, or format characters.",
        "key");

    private static ArgumentException InvalidLength() => new(
        $"The cache key exceeds the {InMemoryKeyValueCache.MaxKeyLengthBytes}-byte UTF-8 limit.",
        "key");

    private static ArgumentException InvalidUnicode() => new(
        "The cache key must contain well-formed Unicode text.",
        "key");

    private static bool IsDisallowed(System.Globalization.UnicodeCategory category) =>
        category is
            System.Globalization.UnicodeCategory.Control or
            System.Globalization.UnicodeCategory.Format or
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator or
            System.Globalization.UnicodeCategory.Surrogate;
}
