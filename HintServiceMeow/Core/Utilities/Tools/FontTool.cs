namespace HintServiceMeow.Core.Utilities.Tools
{
    using System;
    using System.IO;
    using System.IO.Compression;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading.Tasks;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;

    /// <summary>
    /// Used to get the size of the characters.
    /// </summary>
    internal class FontTool : IFontTool
    {
        private const float BaseFontSize = 34.7f;
        private const float BaseFontScale = 1.25f / BaseFontSize;
        private const float DefaultFontWidth = 67.81861f;

        private static readonly float[] ChWidth = CreateDefaultWidthTable();

        static FontTool()
        {
            ConcurrentTaskDispatcher.Instance.Enqueue(() =>
            {
                try
                {
                    using Stream? infoStream = Assembly.GetExecutingAssembly()
                        .GetManifestResourceStream("HintServiceMeow.TextWidth");

                    if (infoStream is null)
                        throw new FileNotFoundException("Could not find text width");

                    using ZipArchive archive = new(infoStream, ZipArchiveMode.Read);
                    ZipArchiveEntry? entry = null;
                    for (int i = 0; i < archive.Entries.Count; i++)
                    {
                        if (archive.Entries[i].Name == "TextWidth")
                        {
                            entry = archive.Entries[i];
                            break;
                        }
                    }

                    if (entry is null)
                        throw new FileNotFoundException("Could not find TextWidth entry");

                    using Stream entryStream = entry.Open();
                    using StreamReader reader = new(entryStream);

                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0)
                            continue;

                        int sep = line.IndexOf(':');
                        if (sep <= 0)
                            continue;

                        if (TryParseCharCode(line, 0, sep, out int code)
                            && (uint)code <= char.MaxValue
                            && TryParseInvariantFloat(line, sep + 1, line.Length, out float value))
                        {
                            ChWidth[code] = value;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                }

                return Task.CompletedTask;
            });
        }

        public static IFontTool Instance { get; } = new FontTool();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float GetCharWidth(char c, float fontSize, TextStyle style)
        {
            if (char.IsControl(c))
                return 0f;

            float ratio = fontSize * BaseFontScale; // 1.25 is estimated value

            if ((style & TextStyle.Bold) != 0)
                ratio *= 1.15f;

            return ChWidth[c] * ratio;
        }

        private static float[] CreateDefaultWidthTable()
        {
            float[] table = new float[65536];
            for (int i = 0; i < table.Length; i++)
            {
                table[i] = DefaultFontWidth;
            }

            return table;
        }

        private static bool TryParseCharCode(string s, int start, int end, out int result)
        {
            int value = 0;
            bool hasDigit = false;
            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    value = (value * 10) + (c - '0');
                    hasDigit = true;
                }
                else if (c != ' ' && c != '\t')
                {
                    result = 0;
                    return false;
                }
            }

            result = value;
            return hasDigit;
        }

        private static bool TryParseInvariantFloat(string s, int start, int end, out float result)
        {
            while (start < end && (s[start] == ' ' || s[start] == '\t'))
                start++;
            while (end > start && (s[end - 1] == ' ' || s[end - 1] == '\t'))
                end--;

            if (start >= end)
            {
                result = 0f;
                return false;
            }

            bool negative = false;
            if (s[start] == '-')
            {
                negative = true;
                start++;
            }
            else if (s[start] == '+')
            {
                start++;
            }

            double intPart = 0;
            double fracPart = 0;
            double fracScale = 1.0;
            bool seenDot = false;
            bool seenDigit = false;

            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    seenDigit = true;
                    if (!seenDot)
                    {
                        intPart = (intPart * 10.0) + (c - '0');
                    }
                    else
                    {
                        fracScale *= 0.1;
                        fracPart += (c - '0') * fracScale;
                    }
                }
                else if (c == '.' && !seenDot)
                {
                    seenDot = true;
                }
                else
                {
                    // Fallback for scientific notation or unusual formats
                    return float.TryParse(
                        s.Substring(negative ? start - 1 : start, end - (negative ? start - 1 : start)),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out result);
                }
            }

            if (!seenDigit)
            {
                result = 0f;
                return false;
            }

            double total = intPart + fracPart;
            result = (float)(negative ? -total : total);
            return true;
        }
    }
}
