namespace HintServiceMeow.Core.Utilities.Parser
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using System.Text;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Parser;
    using HintServiceMeow.Core.Utilities.Tools;

    /// <summary>
    /// Use to calculate the rich text's width.
    /// </summary>
    internal class RichTextParser
    {
        private const float DefaultFontSize = 40f;
        private const int LineInfoCacheGenerationCapacity = 2048;
        private const int MetricCacheGenerationCapacity = 2048;

        private static readonly ConcurrentReadCache<RichTextCacheKey, LineInfo[]> LineInfoCache = new(LineInfoCacheGenerationCapacity, RichTextCacheKeyComparer.Instance);
        private static readonly ConcurrentReadCache<MetricCacheKey, LineMetric[]> MetricCache = new(MetricCacheGenerationCapacity, MetricCacheKeyComparer.Instance);
        private static readonly float[] ScriptScaleTable =
        [
            1f,
            0.5f,
            0.25f,
            0.125f,
            0.0625f,
            0.03125f,
            0.015625f,
            0.0078125f,
            0.00390625f,
        ];

        // Lock
        private readonly object parserLock = new();

        private readonly StringBuilder currentRawLineText = new(100);

        private readonly Stack<float> fontSizeStack = new(8);
        private readonly List<CaseStyle> caseStyleStack = new(4);
        private readonly List<ScriptStyle> scriptStyles = new(4);

        private readonly Stack<HintAlignment> hintAlignmentStack = new(4);

        // Reusable scratch buffers to minimize per-parse list allocations
        private readonly List<LineInfo> linesScratch = new(8);
        private readonly List<LineMetric> metricsScratch = new(8);
        private readonly List<CharacterInfo> charsScratch = new(64);

        // Handling
        private int index;

        // Current line status. Only apply to a single line
        private float pos;
        private float lineHeight = float.MinValue;
        private bool hasLineHeight;
        private float currentLineWidth;
        private float currentLineMaxHeight = float.MinValue;
        private int currentLineCharCount;

        // Line status
        private HintAlignment currentLineAlignment = HintAlignment.Center; // Used since line alignment apply to entire line but can affect multiple line

        // Character status
        private float vOffset;
        private TextStyle style = TextStyle.Normal;
        private float currentFontSize = DefaultFontSize;
        private CaseStyle currentCaseStyle = CaseStyle.Smallcaps;
        private int superscriptCount;
        private int subscriptCount;

        public IReadOnlyList<LineInfo> ParseText(string? text, int size = 20, HintAlignment alignment = HintAlignment.Center)
        {
            if (text is null)
                return new List<LineInfo>().AsReadOnly();

            LineInfo[] parsed = ParseTextInternal(text, size, alignment);
            return new List<LineInfo>(parsed);
        }

        public void ClearStatus()
        {
            index = 0;
            currentRawLineText.Clear();

            currentLineAlignment = HintAlignment.Center;
            hintAlignmentStack.Clear();

            pos = 0f;
            lineHeight = float.MinValue;
            hasLineHeight = false;
            currentLineWidth = 0f;
            currentLineMaxHeight = float.MinValue;
            currentLineCharCount = 0;

            vOffset = 0f;
            style = TextStyle.Normal;
            fontSizeStack.Clear();
            caseStyleStack.Clear();
            scriptStyles.Clear();

            currentFontSize = DefaultFontSize;
            currentCaseStyle = CaseStyle.Smallcaps;
            superscriptCount = 0;
            subscriptCount = 0;
        }

        internal IReadOnlyList<LineInfo> ParseTextReadOnly(string? text, int size = 20, HintAlignment alignment = HintAlignment.Center)
        {
            if (text is null)
                return Array.Empty<LineInfo>();

            return ParseTextInternal(text, size, alignment);
        }

        internal LineMetric[] ParseMetricsReadOnly(string? text, int size = 20)
        {
            if (text is null || text.Length == 0)
                return Array.Empty<LineMetric>();

            return ParseMetricsInternal(text, size);
        }

        private static bool TryParseSizeValue(string text, int start, int length, out float size)
        {
            if (length <= 0)
            {
                size = -1f;
                return false;
            }

            int end = start + length;
            int digitEnd = start;
            long val = 0;
            while (digitEnd < end)
            {
                char c = text[digitEnd];
                if (c < '0' || c > '9')
                    break;
                val = (val * 10) + (c - '0');
                if (val > int.MaxValue)
                {
                    size = -1f;
                    return false;
                }

                digitEnd++;
            }

            if (digitEnd == start)
            {
                size = -1f;
                return false;
            }

            int unitLen = end - digitEnd;
            if (unitLen == 0)
            {
                size = (int)val;
                return true;
            }

            if (unitLen == 1 && text[digitEnd] == '%')
            {
                size = DefaultFontSize * (int)val / 100f;
                return true;
            }

            if (unitLen == 2 && ToAsciiLower(text[digitEnd]) == 'p' && ToAsciiLower(text[digitEnd + 1]) == 'x')
            {
                size = (int)val;
                return true;
            }

            size = -1f;
            return false;
        }

        private static bool TryParseLineHeightValue(string text, int start, int length, out float height)
        {
            if (length <= 0)
            {
                height = -1f;
                return false;
            }

            int end = start + length;
            int posIdx = start;
            double intPart = 0;
            double fracPart = 0;
            double fracScale = 1.0;
            bool seenDot = false;
            bool seenDigit = false;

            while (posIdx < end)
            {
                char c = text[posIdx];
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

                    posIdx++;
                }
                else if (c == '.' && !seenDot)
                {
                    seenDot = true;
                    posIdx++;
                }
                else
                {
                    break;
                }
            }

            if (!seenDigit)
            {
                height = -1f;
                return false;
            }

            float value = (float)(intPart + fracPart);
            int unitLen = end - posIdx;

            if (unitLen == 0)
            {
                height = value;
                return true;
            }

            if (unitLen == 1 && text[posIdx] == '%')
            {
                height = DefaultFontSize * value / 100f;
                return true;
            }

            if (unitLen == 2)
            {
                char u0 = ToAsciiLower(text[posIdx]);
                char u1 = ToAsciiLower(text[posIdx + 1]);
                if (u0 == 'p' && u1 == 'x')
                {
                    height = value;
                    return true;
                }

                if (u0 == 'e' && u1 == 'm')
                {
                    height = DefaultFontSize * value;
                    return true;
                }
            }

            height = -1f;
            return false;
        }

        private static bool TryParseSignedInt(string text, int start, int length, out int value)
        {
            if (length <= 0)
            {
                value = -1;
                return false;
            }

            int end = start + length;
            int i = start;
            bool negative = false;
            if (text[i] == '-')
            {
                negative = true;
                i++;
            }
            else if (text[i] == '+')
            {
                i++;
            }

            if (i >= end)
            {
                value = -1;
                return false;
            }

            long acc = 0;
            bool hasDigit = false;
            while (i < end)
            {
                char c = text[i];
                if (c < '0' || c > '9')
                {
                    value = -1;
                    return false;
                }

                hasDigit = true;
                acc = (acc * 10) + (c - '0');
                if (acc > int.MaxValue + 1L)
                {
                    value = -1;
                    return false;
                }

                i++;
            }

            if (!hasDigit)
            {
                value = -1;
                return false;
            }

            long signed = negative ? -acc : acc;
            if (signed < int.MinValue || signed > int.MaxValue)
            {
                value = -1;
                return false;
            }

            value = (int)signed;
            return true;
        }

        private static bool TryParseAlignValue(string text, int start, int length, out HintAlignment align)
        {
            if (length == 4 && EqualsAsciiLower(text, start, "left"))
            {
                align = HintAlignment.Left;
                return true;
            }

            if (length == 5 && EqualsAsciiLower(text, start, "right"))
            {
                align = HintAlignment.Right;
                return true;
            }

            if (length == 6 && EqualsAsciiLower(text, start, "center"))
            {
                align = HintAlignment.Center;
                return true;
            }

            align = HintAlignment.Center;
            return false;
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

        private static LineMetric[] ParsePlainSingleLineMetrics(string text, int size)
        {
            int len = text.Length;
            if (len == 0)
                return Array.Empty<LineMetric>();

            IFontTool fontTool = FontTool.Instance;
            float totalWidth = 0f;
            float maxHeight = float.MinValue;
            float baseFontSize = size;
            float smallCapsSize = baseFontSize * 0.8f;

            for (int i = 0; i < len; i++)
            {
                char ch = text[i];
                float charFontSize;
                if (char.IsLetter(ch))
                {
                    charFontSize = smallCapsSize;
                    ch = char.ToUpper(ch);
                }
                else
                {
                    charFontSize = baseFontSize;
                }

                totalWidth += fontTool.GetCharWidth(ch, charFontSize, TextStyle.Normal);
                if (charFontSize > maxHeight)
                    maxHeight = charFontSize;
            }

            return [new LineMetric(text, totalWidth, maxHeight)];
        }

        private LineInfo[] ParseTextInternal(string text, int size, HintAlignment alignment)
        {
            RichTextCacheKey cacheKey = new(text, size, alignment);

            // Lock-free cache lookup (zero locks, zero allocations on hit)
            if (LineInfoCache.TryGet(cacheKey, out LineInfo[] cachedResult))
            {
                return cachedResult;
            }

            // Replace linebreak only if present
            string processed = text;
            if (processed.IndexOf("<br>", StringComparison.Ordinal) >= 0)
                processed = processed.Replace("<br>", "\n");
            if (processed.IndexOf("\\n", StringComparison.Ordinal) >= 0)
                processed = processed.Replace("\\n", "\n");

            LineInfo[] result;

            lock (parserLock)
            {
                ClearStatus();
                linesScratch.Clear();
                charsScratch.Clear();

                if (alignment != HintAlignment.Center)
                    hintAlignmentStack.Push(alignment);

                fontSizeStack.Push(size);
                currentFontSize = size;
                caseStyleStack.Add(CaseStyle.Smallcaps);
                currentCaseStyle = CaseStyle.Smallcaps;

                int lineStart = 0;
                int textLen = processed.Length;

                while (index < textLen)
                {
                    // Check if the character is the start of a tag
                    if (processed[index] == '<' && CheckTag(processed))
                    {
                        continue;
                    }

                    // Try change line
                    char ch = processed[index];
                    if (ch == '\n')
                    {
                        AppendCharacter('\n');

                        int lineEnd = index + 1;
                        string rawLine = (lineStart == 0 && lineEnd == textLen)
                            ? processed
                            : processed.Substring(lineStart, lineEnd - lineStart);

                        // Create new line info
                        linesScratch.Add(BuildLineInfo(currentLineAlignment, rawLine));
                        charsScratch.Clear();

                        // Set default alignment for next line
                        currentLineAlignment = hintAlignmentStack.Count > 0 ? hintAlignmentStack.Peek() : HintAlignment.Center;

                        // Clear line status
                        ClearLineStatus();

                        index++;
                        lineStart = index;
                        continue;
                    }

                    AppendCharacter(ch);
                    index++;
                }

                if (charsScratch.Count != 0)
                {
                    string rawLine = lineStart == 0
                        ? processed
                        : processed.Substring(lineStart, textLen - lineStart);

                    linesScratch.Add(BuildLineInfo(currentLineAlignment, rawLine));
                    charsScratch.Clear();
                }

                result = linesScratch.Count == 0 ? Array.Empty<LineInfo>() : linesScratch.ToArray();
                linesScratch.Clear();
            }

            LineInfoCache.Add(cacheKey, result);
            return result;
        }

        private LineMetric[] ParseMetricsInternal(string text, int size)
        {
            MetricCacheKey cacheKey = new(text, size);

            // Lock-free cache lookup (zero locks, zero allocations on hit)
            if (MetricCache.TryGet(cacheKey, out LineMetric[] cachedResult))
            {
                return cachedResult;
            }

            // Lock-free fast path for plain single-line text (no tags, no newlines, no escaped \n)
            if (text.IndexOf('<') < 0 && text.IndexOf('\n') < 0 && text.IndexOf('\\') < 0)
            {
                LineMetric[] plainResult = ParsePlainSingleLineMetrics(text, size);
                MetricCache.Add(cacheKey, plainResult);
                return plainResult;
            }

            // Replace linebreak only if present
            string processed = text;
            if (processed.IndexOf("<br>", StringComparison.Ordinal) >= 0)
                processed = processed.Replace("<br>", "\n");
            if (processed.IndexOf("\\n", StringComparison.Ordinal) >= 0)
                processed = processed.Replace("\\n", "\n");

            LineMetric[] result;

            lock (parserLock)
            {
                ClearStatus();
                metricsScratch.Clear();

                fontSizeStack.Push(size);
                currentFontSize = size;
                caseStyleStack.Add(CaseStyle.Smallcaps);
                currentCaseStyle = CaseStyle.Smallcaps;

                int lineStart = 0;
                int textLen = processed.Length;

                while (index < textLen)
                {
                    if (processed[index] == '<' && CheckTag(processed))
                    {
                        continue;
                    }

                    char ch = processed[index];
                    if (ch == '\n')
                    {
                        AppendCharacterMetricOnly('\n');

                        int lineEnd = index + 1;
                        string rawLine = (lineStart == 0 && lineEnd == textLen)
                            ? processed
                            : processed.Substring(lineStart, lineEnd - lineStart);

                        metricsScratch.Add(BuildLineMetric(rawLine));
                        ClearLineStatus();

                        index++;
                        lineStart = index;
                        continue;
                    }

                    AppendCharacterMetricOnly(ch);
                    index++;
                }

                if (currentLineCharCount != 0)
                {
                    string rawLine = lineStart == 0
                        ? processed
                        : processed.Substring(lineStart, textLen - lineStart);

                    metricsScratch.Add(BuildLineMetric(rawLine));
                }

                result = metricsScratch.Count == 0 ? Array.Empty<LineMetric>() : metricsScratch.ToArray();
                metricsScratch.Clear();
            }

            MetricCache.Add(cacheKey, result);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AppendCharacter(char ch)
        {
            float charFontSize = currentFontSize;

            // Case style
            switch (currentCaseStyle)
            {
                case CaseStyle.Lowercase:
                    ch = char.ToLower(ch);
                    break;
                case CaseStyle.Uppercase:
                case CaseStyle.Allcaps:
                    ch = char.ToUpper(ch);
                    break;
                case CaseStyle.Smallcaps:
                default: // Default to smallcap
                    if (char.IsLetter(ch))
                    {
                        charFontSize *= 0.8f;
                        ch = char.ToUpper(ch);
                    }

                    break;
            }

            // Get height with v-offset
            float chHeight = charFontSize + vOffset;

            // Get character width
            float chWidth = FontTool.Instance.GetCharWidth(ch, charFontSize, style);

            // Script style
            if (superscriptCount > 0)
            {
                chWidth *= superscriptCount < ScriptScaleTable.Length
                    ? ScriptScaleTable[superscriptCount]
                    : (float)Math.Pow(0.5, superscriptCount);
            }

            if (subscriptCount > 0)
            {
                chWidth *= subscriptCount < ScriptScaleTable.Length
                    ? ScriptScaleTable[subscriptCount]
                    : (float)Math.Pow(0.5, subscriptCount);
            }

            currentLineWidth += chWidth;
            if (chHeight > currentLineMaxHeight)
                currentLineMaxHeight = chHeight;

            currentLineCharCount++;
            charsScratch.Add(new CharacterInfo(ch, charFontSize, chWidth, chHeight, vOffset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AppendCharacterMetricOnly(char ch)
        {
            float charFontSize = currentFontSize;

            switch (currentCaseStyle)
            {
                case CaseStyle.Lowercase:
                    ch = char.ToLower(ch);
                    break;
                case CaseStyle.Uppercase:
                case CaseStyle.Allcaps:
                    ch = char.ToUpper(ch);
                    break;
                case CaseStyle.Smallcaps:
                default:
                    if (char.IsLetter(ch))
                    {
                        charFontSize *= 0.8f;
                        ch = char.ToUpper(ch);
                    }

                    break;
            }

            float chHeight = charFontSize + vOffset;
            float chWidth = FontTool.Instance.GetCharWidth(ch, charFontSize, style);

            if (superscriptCount > 0)
            {
                chWidth *= superscriptCount < ScriptScaleTable.Length
                    ? ScriptScaleTable[superscriptCount]
                    : (float)Math.Pow(0.5, superscriptCount);
            }

            if (subscriptCount > 0)
            {
                chWidth *= subscriptCount < ScriptScaleTable.Length
                    ? ScriptScaleTable[subscriptCount]
                    : (float)Math.Pow(0.5, subscriptCount);
            }

            currentLineWidth += chWidth;
            if (chHeight > currentLineMaxHeight)
                currentLineMaxHeight = chHeight;

            currentLineCharCount++;
        }

        private LineInfo BuildLineInfo(HintAlignment align, string rawText)
        {
            int count = charsScratch.Count;
            CharacterInfo[] chArray = count == 0 ? Array.Empty<CharacterInfo>() : charsScratch.ToArray();
            float computedHeight = count == 0 ? 0f : (hasLineHeight ? lineHeight : currentLineMaxHeight);
            float computedWidth = count == 0 ? 0f : currentLineWidth;

            return new LineInfo(
                chArray,
                align,
                lineHeight,
                hasLineHeight,
                pos,
                rawText,
                computedWidth,
                computedHeight);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private LineMetric BuildLineMetric(string rawText)
        {
            float computedHeight = currentLineCharCount == 0 ? 0f : (hasLineHeight ? lineHeight : currentLineMaxHeight);
            float computedWidth = currentLineCharCount == 0 ? 0f : currentLineWidth;
            return new LineMetric(rawText, computedWidth, computedHeight);
        }

        private void ClearLineStatus() // Clear status that applies to current line
        {
            pos = 0f;
            lineHeight = float.MinValue;
            hasLineHeight = false;
            currentLineWidth = 0f;
            currentLineMaxHeight = float.MinValue;
            currentLineCharCount = 0;
        }

        private bool CheckTag(string text)
        {
            int tagStart = index;
            int tagEndIndex = text.IndexOf('>', tagStart + 1);

            if (tagEndIndex == -1)
                return false;

            int tagLength = tagEndIndex - tagStart + 1;
            if (!Tags.IsTag(text, tagStart, tagLength))
                return false;

            index = tagEndIndex + 1; // Move cursor to the end of the tag
            TryHandleTag(text, tagStart, tagLength);
            return true;
        }

        private bool TryHandleTag(string text, int start, int length)
        {
            if (length < 3)
                return false;

            // Handle end tag
            if (text[start + 1] == '/')
            {
                int nameStart = start + 2;
                int nameLen = length - 3;

                switch (nameLen)
                {
                    case 1:
                        char c = ToAsciiLower(text[nameStart]);
                        if (c == 'b')
                        {
                            style &= ~TextStyle.Bold;
                            return true;
                        }

                        if (c == 'i')
                        {
                            style &= ~TextStyle.Italic;
                            return true;
                        }

                        return false;

                    case 3:
                        if (EqualsAsciiLower(text, nameStart, "sup"))
                        {
                            int idx = scriptStyles.LastIndexOf(ScriptStyle.Superscript);
                            if (idx != -1)
                            {
                                scriptStyles.RemoveAt(idx);
                                superscriptCount--;
                            }

                            return true;
                        }

                        if (EqualsAsciiLower(text, nameStart, "sub"))
                        {
                            int idx = scriptStyles.LastIndexOf(ScriptStyle.Subscript);
                            if (idx != -1)
                            {
                                scriptStyles.RemoveAt(idx);
                                subscriptCount--;
                            }

                            return true;
                        }

                        return false;

                    case 4:
                        if (EqualsAsciiLower(text, nameStart, "size"))
                        {
                            if (fontSizeStack.Count > 0)
                                fontSizeStack.Pop();
                            currentFontSize = fontSizeStack.Count > 0 ? (int)fontSizeStack.Peek() : DefaultFontSize;
                            return true;
                        }

                        return false;

                    case 5:
                        if (EqualsAsciiLower(text, nameStart, "align"))
                        {
                            if (hintAlignmentStack.Count > 0)
                                hintAlignmentStack.Pop();
                            return true;
                        }

                        return false;

                    case 7:
                        if (EqualsAsciiLower(text, nameStart, "voffset"))
                        {
                            vOffset = 0f;
                            return true;
                        }

                        if (EqualsAsciiLower(text, nameStart, "allcaps"))
                        {
                            RemoveCaseStyle(CaseStyle.Allcaps);
                            return true;
                        }

                        return false;

                    case 9:
                        if (EqualsAsciiLower(text, nameStart, "lowercase"))
                        {
                            RemoveCaseStyle(CaseStyle.Lowercase);
                            return true;
                        }

                        if (EqualsAsciiLower(text, nameStart, "uppercase"))
                        {
                            RemoveCaseStyle(CaseStyle.Uppercase);
                            return true;
                        }

                        if (EqualsAsciiLower(text, nameStart, "smallcaps"))
                        {
                            RemoveCaseStyle(CaseStyle.Smallcaps);
                            return true;
                        }

                        return false;

                    default:
                        return false;
                }
            }

            // Handle start tag
            int contentStart = start + 1;
            int contentEnd = start + length - 1; // index of '>'
            int eqIndex = -1;
            for (int i = contentStart; i < contentEnd; i++)
            {
                if (text[i] == '=')
                {
                    eqIndex = i;
                    break;
                }
            }

            if (eqIndex == -1)
            {
                // Parameterless start tags
                int nameLen = contentEnd - contentStart;
                switch (nameLen)
                {
                    case 1:
                        char c = ToAsciiLower(text[contentStart]);
                        if (c == 'b')
                        {
                            style |= TextStyle.Bold;
                            return true;
                        }

                        if (c == 'i')
                        {
                            style |= TextStyle.Italic;
                            return true;
                        }

                        return false;

                    case 3:
                        if (EqualsAsciiLower(text, contentStart, "sup"))
                        {
                            scriptStyles.Add(ScriptStyle.Superscript);
                            superscriptCount++;
                            return true;
                        }

                        if (EqualsAsciiLower(text, contentStart, "sub"))
                        {
                            scriptStyles.Add(ScriptStyle.Subscript);
                            subscriptCount++;
                            return true;
                        }

                        return false;

                    case 7:
                        if (EqualsAsciiLower(text, contentStart, "allcaps"))
                        {
                            PushCaseStyle(CaseStyle.Allcaps);
                            return true;
                        }

                        return false;

                    case 9:
                        if (EqualsAsciiLower(text, contentStart, "lowercase"))
                        {
                            PushCaseStyle(CaseStyle.Lowercase);
                            return true;
                        }

                        if (EqualsAsciiLower(text, contentStart, "uppercase"))
                        {
                            PushCaseStyle(CaseStyle.Uppercase);
                            return true;
                        }

                        if (EqualsAsciiLower(text, contentStart, "smallcaps"))
                        {
                            PushCaseStyle(CaseStyle.Smallcaps);
                            return true;
                        }

                        return false;

                    default:
                        return false;
                }
            }
            else
            {
                // Parameterized start tags: <name=value>
                int nameLen = eqIndex - contentStart;
                int valStart = eqIndex + 1;
                int valLen = contentEnd - valStart;

                switch (nameLen)
                {
                    case 3:
                        if (EqualsAsciiLower(text, contentStart, "pos") && TryParseSignedInt(text, valStart, valLen, out int posVal))
                        {
                            pos = posVal;
                            return true;
                        }

                        return false;

                    case 4:
                        if (EqualsAsciiLower(text, contentStart, "size") && TryParseSizeValue(text, valStart, valLen, out float parsedSize))
                        {
                            fontSizeStack.Push(parsedSize);
                            currentFontSize = (int)parsedSize;
                            return true;
                        }

                        return false;

                    case 5:
                        if (EqualsAsciiLower(text, contentStart, "align") && TryParseAlignValue(text, valStart, valLen, out HintAlignment parsedAlign))
                        {
                            hintAlignmentStack.Push(parsedAlign);
                            currentLineAlignment = parsedAlign;
                            return true;
                        }

                        return false;

                    case 7:
                        if (EqualsAsciiLower(text, contentStart, "voffset") && TryParseSignedInt(text, valStart, valLen, out int vOffVal))
                        {
                            vOffset = vOffVal;
                            return true;
                        }

                        return false;

                    case 11:
                        if (EqualsAsciiLower(text, contentStart, "line-height") && TryParseLineHeightValue(text, valStart, valLen, out float parsedHeight))
                        {
                            hasLineHeight = true;
                            lineHeight = parsedHeight;
                            return true;
                        }

                        return false;

                    default:
                        return false;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PushCaseStyle(CaseStyle cs)
        {
            caseStyleStack.Add(cs);
            currentCaseStyle = cs;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemoveCaseStyle(CaseStyle cs)
        {
            int idx = caseStyleStack.LastIndexOf(cs);
            if (idx != -1)
            {
                caseStyleStack.RemoveAt(idx);
                currentCaseStyle = caseStyleStack.Count > 0 ? caseStyleStack[caseStyleStack.Count - 1] : default;
            }
        }

        private readonly struct RichTextCacheKey : IEquatable<RichTextCacheKey>
        {
            private readonly string text;
            private readonly int size;
            private readonly HintAlignment alignment;
            private readonly int hashCode;

            public RichTextCacheKey(string text, int size, HintAlignment alignment)
            {
                this.text = text;
                this.size = size;
                this.alignment = alignment;
                unchecked
                {
                    int h = text.GetHashCode();
                    h = (h * 397) ^ size;
                    h = (h * 397) ^ (int)alignment;
                    hashCode = h;
                }
            }

            public bool Equals(RichTextCacheKey other)
                => size == other.size && alignment == other.alignment && string.Equals(text, other.text, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is RichTextCacheKey other && Equals(other);

            public override int GetHashCode() => hashCode;
        }

        private readonly struct MetricCacheKey : IEquatable<MetricCacheKey>
        {
            private readonly string text;
            private readonly int size;
            private readonly int hashCode;

            public MetricCacheKey(string text, int size)
            {
                this.text = text;
                this.size = size;
                unchecked
                {
                    hashCode = (text.GetHashCode() * 397) ^ size;
                }
            }

            public bool Equals(MetricCacheKey other)
                => size == other.size && string.Equals(text, other.text, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is MetricCacheKey other && Equals(other);

            public override int GetHashCode() => hashCode;
        }

        private sealed class RichTextCacheKeyComparer : IEqualityComparer<RichTextCacheKey>
        {
            public static readonly RichTextCacheKeyComparer Instance = new();

            public bool Equals(RichTextCacheKey x, RichTextCacheKey y) => x.Equals(y);

            public int GetHashCode(RichTextCacheKey obj) => obj.GetHashCode();
        }

        private sealed class MetricCacheKeyComparer : IEqualityComparer<MetricCacheKey>
        {
            public static readonly MetricCacheKeyComparer Instance = new();

            public bool Equals(MetricCacheKey x, MetricCacheKey y) => x.Equals(y);

            public int GetHashCode(MetricCacheKey obj) => obj.GetHashCode();
        }
    }
}
