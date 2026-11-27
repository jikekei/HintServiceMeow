namespace HintServiceMeow.Core.Models.Parser
{
    using System;
    using System.Collections.Generic;
    using HintServiceMeow.Core.Enum;

    internal readonly struct LineInfo
    {
        public LineInfo(IReadOnlyList<CharacterInfo> characters, HintAlignment alignment, float lineHeight, bool hasLineHeight, float pos, string rawText)
        {
            Characters = characters ?? throw new ArgumentNullException(nameof(characters), "Characters cannot be null.");

            Alignment = alignment;
            LineHeight = lineHeight;
            HasLineHeight = hasLineHeight;
            Pos = pos;

            RawText = rawText;

            int count = Characters.Count;
            if (count == 0)
            {
                Height = 0f;
                Width = 0f;
            }
            else
            {
                float maxHeight = float.MinValue;
                float totalWidth = 0f;
                for (int i = 0; i < count; i++)
                {
                    CharacterInfo c = Characters[i];
                    totalWidth += c.Width;
                    if (c.Height > maxHeight)
                        maxHeight = c.Height;
                }

                Height = HasLineHeight ? LineHeight : maxHeight;
                Width = totalWidth;
            }
        }

        internal LineInfo(IReadOnlyList<CharacterInfo> characters, HintAlignment alignment, float lineHeight, bool hasLineHeight, float pos, string rawText, float width, float height)
        {
            Characters = characters ?? throw new ArgumentNullException(nameof(characters), "Characters cannot be null.");

            Alignment = alignment;
            LineHeight = lineHeight;
            HasLineHeight = hasLineHeight;
            Pos = pos;

            RawText = rawText;
            Width = width;
            Height = height;
        }

        /// <summary>
        /// Gets a list of character info that include all the characters after parsed. Include the line break at the end(if exist).
        /// </summary>
        public IReadOnlyList<CharacterInfo> Characters { get; }

        public HintAlignment Alignment { get; }

        public float LineHeight { get; }

        public bool HasLineHeight { get; }

        public float Pos { get; }

        public string RawText { get; }

        public float Width { get; }

        public float Height { get; }
    }
}
