namespace HintServiceMeow.Core.Utilities.Parser
{
    using System.Runtime.CompilerServices;

    internal static class Tags
    {
        public static bool IsTag(string tag)
        {
            if (string.IsNullOrEmpty(tag))
                return false;

            return IsTag(tag, 0, tag.Length);
        }

        public static bool IsTag(string text, int start, int length)
        {
            if (length < 3)
                return false;

            if (text[start] != '<')
                return false;

            if (text[start + 1] == '/')
                return IsKnownTagName(text, start + 2, length - 3);

            int nameStart = start + 1;
            int contentEnd = start + length - 1;
            int nameEnd = contentEnd;
            for (int i = nameStart; i < contentEnd; i++)
            {
                if (text[i] == '=')
                {
                    nameEnd = i;
                    break;
                }
            }

            return IsKnownTagName(text, nameStart, nameEnd - nameStart);
        }

        public static bool IsEndTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return false;

            if (tag.Length < 4 || tag[0] != '<' || tag[1] != '/')
                return false;

            return IsKnownTagName(tag, 2, tag.Length - 3);
        }

        public static bool IsStartTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return false;

            if (tag.Length < 3 || tag[0] != '<' || tag[1] == '/')
                return false;

            int contentEnd = tag.Length - 1;
            int nameEnd = contentEnd;
            for (int i = 1; i < contentEnd; i++)
            {
                if (tag[i] == '=')
                {
                    nameEnd = i;
                    break;
                }
            }

            return IsKnownTagName(tag, 1, nameEnd - 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsKnownTagName(string s, int start, int len)
        {
            if (len <= 0)
                return false;

            char first = ToAsciiLower(s[start]);

            switch (len)
            {
                case 1:
                    return first == 'b' || first == 'i' || first == 's' || first == 'u';
                case 3:
                    if (first == 'p')
                        return EqualsAsciiLower(s, start, "pos");
                    if (first == 's')
                        return EqualsAsciiLower(s, start, "sub") || EqualsAsciiLower(s, start, "sup");
                    return false;
                case 4:
                    return first switch
                    {
                        'f' => EqualsAsciiLower(s, start, "font"),
                        'l' => EqualsAsciiLower(s, start, "link"),
                        'm' => EqualsAsciiLower(s, start, "mark"),
                        'n' => EqualsAsciiLower(s, start, "nobr"),
                        'p' => EqualsAsciiLower(s, start, "page"),
                        's' => EqualsAsciiLower(s, start, "size"),
                        _ => false,
                    };
                case 5:
                    return first switch
                    {
                        'a' => EqualsAsciiLower(s, start, "align") || EqualsAsciiLower(s, start, "alpha"),
                        'c' => EqualsAsciiLower(s, start, "color"),
                        's' => EqualsAsciiLower(s, start, "space") || EqualsAsciiLower(s, start, "style"),
                        'w' => EqualsAsciiLower(s, start, "width"),
                        _ => false,
                    };
                case 6:
                    return first switch
                    {
                        'c' => EqualsAsciiLower(s, start, "cspace"),
                        'i' => EqualsAsciiLower(s, start, "indent"),
                        'm' => EqualsAsciiLower(s, start, "margin") || EqualsAsciiLower(s, start, "mspace"),
                        'r' => EqualsAsciiLower(s, start, "rotate"),
                        's' => EqualsAsciiLower(s, start, "sprite"),
                        _ => false,
                    };
                case 7:
                    return first switch
                    {
                        'a' => EqualsAsciiLower(s, start, "allcaps"),
                        'n' => EqualsAsciiLower(s, start, "noparse"),
                        'v' => EqualsAsciiLower(s, start, "voffset"),
                        _ => false,
                    };
                case 8:
                    return first == 'g' && EqualsAsciiLower(s, start, "gradient");
                case 9:
                    return first switch
                    {
                        'l' => EqualsAsciiLower(s, start, "lowercase"),
                        's' => EqualsAsciiLower(s, start, "smallcaps"),
                        'u' => EqualsAsciiLower(s, start, "uppercase"),
                        _ => false,
                    };
                case 11:
                    return first switch
                    {
                        'f' => EqualsAsciiLower(s, start, "font-weight"),
                        'l' => EqualsAsciiLower(s, start, "line-height") || EqualsAsciiLower(s, start, "line-indent"),
                        _ => false,
                    };
                case 13:
                    return first == 's' && EqualsAsciiLower(s, start, "strikethrough");
                default:
                    return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static char ToAsciiLower(char c) => (c >= 'A' && c <= 'Z') ? (char)(c | 0x20) : c;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EqualsAsciiLower(string s, int start, string lowerLiteral)
        {
            for (int i = 0; i < lowerLiteral.Length; i++)
            {
                if (ToAsciiLower(s[start + i]) != lowerLiteral[i])
                    return false;
            }

            return true;
        }
    }
}
